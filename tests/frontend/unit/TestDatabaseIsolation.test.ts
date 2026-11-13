import { afterEach, beforeAll, describe, expect, it } from 'vitest'
import { overrideDatabaseForTests, useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import { lazyTestDatabase, openTestDatabase, truncateTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'

/**
 * Unit tests used to write to the dev database through `useDb()`'s default URL (accounts such as
 * `usr-test-entra-001` appeared there). The Vitest setup now puts an in-memory PGlite database
 * behind `useDb()`, and without it `useDb()` refuses every URL except TEST_DATABASE_URL.
 */
describe('unit-test database isolation', () => {
  beforeAll(openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS)

  afterEach(() => {
    overrideDatabaseForTests(() => lazyTestDatabase)
  })

  it('answers useDb() with the in-memory database migrated to the current schema', async () => {
    await useDb().insert(hbSchema.user).values({ id: 'usr-isolation-1', name: 'Isolation', email: 'isolation@test.invalid' })
    const rows = await useDb().select().from(hbSchema.user)
    expect(rows.map(r => r.id)).toEqual(['usr-isolation-1'])
    await truncateTestDatabase()
    expect(await useDb().select().from(hbSchema.user)).toEqual([])
  })

  it('refuses the dev database and DATABASE_URL when no test database is installed', () => {
    const previous = { url: process.env.DATABASE_URL, test: process.env.TEST_DATABASE_URL }
    process.env.DATABASE_URL = 'postgres://nuxt_frontend:pw@localhost:5432/heimdall_dev_db'
    delete process.env.TEST_DATABASE_URL
    overrideDatabaseForTests(null)
    try {
      expect(() => useDb()).toThrow(/must not use a real database/)
    } finally {
      if (previous.url === undefined) delete process.env.DATABASE_URL
      else process.env.DATABASE_URL = previous.url
      if (previous.test !== undefined) process.env.TEST_DATABASE_URL = previous.test
    }
  })
})
