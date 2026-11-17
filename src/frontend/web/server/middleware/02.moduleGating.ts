import { defineEventHandler, getRequestURL } from 'h3'
import { assertModuleEnabled } from '~~/server/utils/featureFlags'

/**
 * 503 for the BFF's own routes of a disabled module. The generic proxy (`/api/proxy/...`) is gated in its
 * route, on the backend path it forwards (with or without `v1/`): server/api/proxy/[...path].ts.
 */
export default defineEventHandler((event) => {
  const url = getRequestURL(event)
  const pathname = url.pathname.toLowerCase()

  if (
    pathname.startsWith('/api/tickets') ||
    pathname.startsWith('/api/delegations') ||
    pathname.startsWith('/api/dedications') ||
    pathname.startsWith('/api/terminal/ticket') ||
    pathname.startsWith('/api/technicians') ||
    pathname === '/api/tasks' ||
    pathname.startsWith('/api/tasks/') ||
    pathname.startsWith('/api/integrations/task-trackers')
  ) {
    assertModuleEnabled('ticketing')
  } else if (
    pathname.startsWith('/api/inventory') ||
    pathname.startsWith('/api/parts')
  ) {
    assertModuleEnabled('inventory')
  } else if (
    pathname.startsWith('/api/telemetry') ||
    pathname.startsWith('/api/kpi')
  ) {
    assertModuleEnabled('telemetry')
  }
})
