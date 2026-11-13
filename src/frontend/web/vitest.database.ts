import { readFileSync } from 'node:fs'
import { beforeAll } from 'vitest'
import path from 'node:path'
import { PGlite } from '@electric-sql/pglite'
import { drizzle } from 'drizzle-orm/pglite'
import * as schema from './server/database/drizzle/schema'
import type { HeimdallDatabase } from './server/utils/db'

/**
 * In-memory PostgreSQL (PGlite) for unit tests, so no test ever writes to the dev database.
 *
 * `vitest.setup.ts` installs it as the database behind `useDb()`. It is created lazily, on the first
 * query of a test file (a PGlite instance costs a few seconds and ~100 MB, and most test files never
 * query), with every Drizzle migration of `server/database/drizzle` applied - so the tests also prove
 * the migrations build the schema the code uses. Each test file gets its own empty database;
 * `closeTestDatabase()` (run after every file) frees it.
 *
 * A file whose tests reach the database must open it in `beforeAll` (`useTestDatabase()`): opening
 * it lazily inside a test spends PGlite's start-up plus every migration (~5 s alone, far more with
 * parallel workers) against that test's 5 s timeout, which is what made such files time out under
 * load. A lazy open still works but logs a warning naming the fix.
 */

// `import.meta.url` is not a file URL under the jsdom environment; Vitest provides __dirname.
const MIGRATIONS_DIR = `${path.resolve(__dirname, 'server/database/drizzle')}/`

let client: PGlite | null = null
let database: HeimdallDatabase | null = null
let migrated: Promise<void> = Promise.resolve()
/** True while `openTestDatabase` is creating the database (anything else is a lazy open inside a test). */
let openingExplicitly = false

/** Time a test file should allow its first database use (PGlite start-up plus all migrations). */
export const TEST_DATABASE_STARTUP_TIMEOUT_MS = 60_000

/** SQL of every migration in journal order (drizzle-kit's `--> statement-breakpoint` markers removed). */
export function readMigrationSql(): string {
  const journal = JSON.parse(readFileSync(`${MIGRATIONS_DIR}meta/_journal.json`, 'utf8')) as { entries: Array<{ tag: string }> }
  return journal.entries
    .map(entry => readFileSync(`${MIGRATIONS_DIR}${entry.tag}.sql`, 'utf8').replaceAll('--> statement-breakpoint', ''))
    .join('\n;\n')
}

/** The test database, created (and migrated) on first use. */
export function getTestDatabase(): HeimdallDatabase {
  if (database) return database
  if (!openingExplicitly) {
    console.warn('[vitest.database] The test database was opened lazily inside a test; its start-up then counts against '
      + 'that test\'s timeout. Call useTestDatabase() (or beforeAll(openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS)) in this file.')
  }
  client = new PGlite()
  // PGlite runs queries one at a time in submission order, so every query issued after this call
  // (including the synchronous `useDb()` callers) waits for the migrations to finish.
  migrated = client.exec(readMigrationSql()).then(() => undefined, (err) => {
    console.error('[vitest.database] applying the Drizzle migrations to PGlite failed:', err)
    throw err
  })
  database = drizzle(client, { schema }) as unknown as HeimdallDatabase
  return database
}

/**
 * Opens (and migrates) the test database up front. Call it from `beforeAll` with
 * {@link TEST_DATABASE_STARTUP_TIMEOUT_MS} so the start-up cost does not count against one test.
 */
export async function openTestDatabase(): Promise<HeimdallDatabase> {
  openingExplicitly = true
  let db: HeimdallDatabase
  try {
    db = getTestDatabase()
  } finally {
    openingExplicitly = false
  }
  await migrated
  return db
}

/**
 * Registers `beforeAll(openTestDatabase)` with the start-up timeout, for test files whose code under
 * test reaches the database (directly or through a store / Better-Auth).
 */
export function useTestDatabase(): void {
  beforeAll(openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS)
}

/**
 * A stand-in that creates the real test database only when a property is first read, so importing
 * modules that call `useDb()` at load time (Better-Auth's adapter) costs nothing.
 */
// Schema metadata (`db._`) for readers that only inspect it - Better-Auth's Drizzle adapter reads it
// when it is constructed - so they do not open the database.
const schemaMetadata = (drizzle.mock({ schema }) as any)._

export const lazyTestDatabase: HeimdallDatabase = new Proxy({} as HeimdallDatabase, {
  get(_target, property) {
    if (property === '_' && !database) return schemaMetadata
    const db = getTestDatabase() as any
    const value = Reflect.get(db, property, db)
    return typeof value === 'function' ? value.bind(db) : value
  },
  has(_target, property) {
    return Reflect.has(getTestDatabase() as object, property)
  }
})

/** True once a test of the current file has queried the database. */
export function isTestDatabaseOpen(): boolean {
  return client !== null
}

/** Deletes every row of every `auth` table (between tests that need a clean slate). */
export async function truncateTestDatabase(): Promise<void> {
  if (!client) return
  const { rows } = await client.query<{ tablename: string }>(`SELECT tablename FROM pg_tables WHERE schemaname = 'auth'`)
  if (rows.length === 0) return
  await client.exec(`TRUNCATE ${rows.map(r => `"auth"."${r.tablename}"`).join(', ')} CASCADE`)
}

export async function closeTestDatabase(): Promise<void> {
  const open = client
  client = null
  database = null
  if (open) await open.close().catch(() => {})
}
