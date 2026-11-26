import type { StudioConfig } from 'better-auth-studio'
import { auth } from './server/utils/auth'
import { useDb } from './server/utils/db'
import { createDrizzleEventsProvider, studioEventsProviderFor } from './server/utils/studioEventsProvider'

const db = useDb()
// Heimdall audit types (mfa.*) mapped / filtered to Studio's event types; the stored rows keep theirs.
const eventsProvider = studioEventsProviderFor(createDrizzleEventsProvider())

/**
 * `schema` is read by Studio's event table helpers (default `public`) but missing from its
 * `StudioConfig` type, so the block is typed with it explicitly.
 */
const events: NonNullable<StudioConfig['events']> & { schema: string } = {
  enabled: true,
  provider: eventsProvider,
  client: db,
  clientType: 'drizzle',
  tableName: 'auth_events',
  schema: 'auth',
  liveMarquee: {
    enabled: true,
    pollInterval: 2000
  }
}

const config: StudioConfig = {
  auth,
  basePath: process.env.STUDIO_BASE_PATH || '/admin/studio',
  metadata: {
    title: 'Heimdall Identity Studio',
    company: {
      name: 'Heimdall Industrial Security',
      website: 'http://localhost:3000'
    },
    theme: 'dark'
  },
  access: {
    // The platform administrators. Studio's own role check only guards its `verify` path; who may reach Studio
    // at all is decided by server/utils/studioWriteGuard.ts (`mayUseStudio`) on the Heimdall session.
    roles: ['system_admin', 'heimdall_admin', 'admin'],
    ...(process.env.STUDIO_ALLOWED_IPS ? {
      allowIpAddresses: process.env.STUDIO_ALLOWED_IPS.split(',').map(s => s.trim())
    } : {})
  },
  events
}

export default config
