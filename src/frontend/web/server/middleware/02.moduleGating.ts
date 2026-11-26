import { defineEventHandler } from 'h3'
import { assertModuleEnabled } from '~~/server/utils/featureFlags'
import { routedPath } from '~~/server/utils/requestPath'

/**
 * 503 for the BFF's own routes of a disabled module. Calls the browser makes to the backend's `/api/v1/*` directly
 * (server/api/v1/[...path].ts) are gated by the backend itself (`ModuleGateMiddleware`, 503 `ModuleDisabled`).
 * Decides on the path the router matches (server/utils/requestPath.ts), not on a normalised URL.
 */
export default defineEventHandler((event) => {
  const pathname = routedPath(event).toLowerCase()

  // Only prefixes of BFF routes that still exist (docs/architecture/FRONTEND_AND_PWA.md, "What Nitro still serves").
  if (
    pathname.startsWith('/api/tickets') ||
    pathname.startsWith('/api/terminal/ticket') ||
    pathname.startsWith('/api/integrations/task-trackers')
  ) {
    assertModuleEnabled('ticketing')
  } else if (pathname.startsWith('/api/inventory')) {
    assertModuleEnabled('inventory')
  } else if (pathname.startsWith('/api/telemetry')) {
    assertModuleEnabled('telemetry')
  }
})
