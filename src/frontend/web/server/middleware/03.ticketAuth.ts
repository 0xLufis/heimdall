import { defineEventHandler, getRequestURL } from 'h3'
import { requireUser } from '~~/server/utils/authz'

/**
 * The BFF ticket routes (`/api/tickets/**`) read and change the ticket store, so they need a
 * signed-in caller (401 otherwise). The station kiosk is not affected: it uses its own
 * `/api/terminal/*` routes, which authenticate the terminal instead (server/utils/terminalAuth.ts).
 */
export function isTicketApiPath(pathname: string): boolean {
  const p = pathname.toLowerCase().replace(/\/+$/, '')
  return p === '/api/tickets' || p.startsWith('/api/tickets/')
}

export default defineEventHandler(async (event) => {
  if (!isTicketApiPath(getRequestURL(event).pathname)) return
  await requireUser(event)
})
