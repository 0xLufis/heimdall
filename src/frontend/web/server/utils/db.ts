import { drizzle, type PostgresJsDatabase } from 'drizzle-orm/postgres-js';
import postgres from 'postgres';
import * as schema from '../database/drizzle/schema';

/**
 * The Drizzle database of the `auth` schema. Typed as the postgres-js driver the BFF runs on; the
 * Vitest PGlite database (`vitest.database.ts`) has the same query API.
 */
export type HeimdallDatabase = PostgresJsDatabase<typeof schema>;

/** Development default; never used in production or under Vitest. */
const DEV_DATABASE_URL = "postgres://nuxt_frontend:your_frontend_pw@localhost:5432/heimdall_dev_db";

let connection: ReturnType<typeof postgres> | null = null;
let database: HeimdallDatabase | null = null;
let databaseOverride: (() => HeimdallDatabase) | null = null;

/**
 * Replaces the database `useDb()` returns. Only for the Vitest setup (`vitest.database.ts`), which
 * installs an in-memory PGlite database so unit tests never write to a real one; `null` restores
 * the default resolution.
 */
export function overrideDatabaseForTests(factory: (() => HeimdallDatabase) | null): void {
   databaseOverride = factory;
}

function resolveDatabaseUrl(): string {
   // Under Vitest only an explicit TEST_DATABASE_URL reaches a server: neither the runtime config,
   // DATABASE_URL (often exported in a developer's shell) nor the dev default. Unit tests used to
   // write accounts such as `usr-test-entra-001` into the dev database.
   if (process.env.VITEST === 'true') {
      const testUrl = process.env.TEST_DATABASE_URL;
      if (!testUrl) {
         throw new Error("Unit tests must not use a real database: vitest.database.ts installs an in-memory one; set TEST_DATABASE_URL to use a dedicated test server.");
      }
      return testUrl;
   }

   let configDatabaseUrl = '';
   try {
      configDatabaseUrl = useRuntimeConfig()?.databaseUrl as string;
   } catch {
      // Standalone context (scripts): useRuntimeConfig is not initialized.
   }
   const isDev = process.env.NODE_ENV !== 'production';
   const dbUrl = configDatabaseUrl || process.env.DATABASE_URL || (isDev ? DEV_DATABASE_URL : undefined);
   if (!dbUrl) {
      throw new Error("CRITICAL SECURITY CONFIGURATION ERROR: DATABASE_URL must be specified via environment variables in production.");
   }
   return dbUrl;
}

/** The shared Drizzle instance (one connection pool per process). */
export const useDb = (): HeimdallDatabase => {
   if (databaseOverride) return databaseOverride();
   if (database) return database;

   const dbUrl = resolveDatabaseUrl();
   const isDev = process.env.NODE_ENV !== 'production';
   const useSsl = dbUrl.includes('sslmode=require') || dbUrl.includes('ssl=true');
   connection = postgres(dbUrl, {
      ...(useSsl ? { ssl: { rejectUnauthorized: !isDev } } : {})
   });
   database = drizzle(connection, { schema });
   return database;
};
