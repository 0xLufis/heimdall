import { defineEventHandler } from 'h3'
import { routedPath } from '~~/server/utils/requestPath'
import { BODY_LIMITS, limitRouteBody } from '~~/server/utils/requestBodyLimit'

/**
 * Paths whose handlers stream the body to the backend with their own limit (`proxyWithBodyLimit`): the `/api/v1`
 * pass-through (30 MB, the backend's own limit), `/hubs` and the task tracker webhook relay. Buffering them here
 * would hold uploads in memory that are now streamed.
 */
function streamsItsOwnBody(p: string): boolean {
  return p === '/hubs' || p.startsWith('/hubs/') ||
    p.startsWith('/api/integrations/task-trackers/webhooks/') ||
    ((p === '/api/v1' || p.startsWith('/api/v1/')) && !p.startsWith('/api/v1/automation/') && !p.startsWith('/api/v1/certificatemanagement/'))
}

/**
 * The body limit for a request path (security review r10 D-3), or null when the route enforces its own on the
 * stream. Every other `/api` route and Identity Studio gets {@link BODY_LIMITS.route} (1 MiB), the document imports
 * and ticket attachments their larger limits, OCSP its 64 KiB.
 */
export function routeBodyLimit(path: string): number | null {
  const p = path.toLowerCase()
  if (streamsItsOwnBody(p)) return null
  if (p.startsWith('/api/v1/certificatemanagement/')) return BODY_LIMITS.ocsp
  if (/^\/api\/tickets\/[^/]+\/attachments\/?$/.test(p)) return BODY_LIMITS.attachment
  if (p === '/api/inventory/machine-import' || p === '/api/tickets/templates/import') return BODY_LIMITS.document
  if (p === '/api' || p.startsWith('/api/') || p === '/admin/studio' || p.startsWith('/admin/studio/')) return BODY_LIMITS.route
  return null
}

/**
 * Caps the request body of every BFF route that reads it itself (h3's `readBody`, `readMultipartFormData`,
 * Better-Auth, Identity Studio), on the stream: a chunked body no longer gets past a route's Content-Length check,
 * and anonymous routes (OCSP, the automation key routes) cannot make the BFF buffer gigabytes.
 */
export default defineEventHandler((event) => {
  const limit = routeBodyLimit(routedPath(event))
  if (limit !== null) limitRouteBody(event, limit)
})
