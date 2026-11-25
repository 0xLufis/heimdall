import { createError, defineEventHandler, getRequestURL } from 'h3'
import { backendAuthHeaders, sanitizeProxyPath } from '../../utils/backendProxy'
import { backendBaseUrl } from '../../utils/backendBaseUrl'
import { getAuthenticatedUser } from '../../utils/authHelper'
import { BODY_LIMITS, proxyWithBodyLimit } from '../../utils/requestBodyLimit'

/**
 * Same-origin SignalR endpoint (`/hubs/*` -> backend `/hubs/*`) for the HTTP legs of a hub
 * connection: negotiate, Server-Sent Events and long polling.
 *
 * The browser cannot hand the hub a token: the Better-Auth session cookie is httpOnly. So the BFF
 * authenticates the call itself, like every other backend call: the session bearer and the
 * session's organisation from `backendAuthHeaders`, never the raw cookie jar or a client-chosen
 * `X-Organization-Id`. The backend's MaintenanceHub (`MaintenanceOperations` policy) then sees the
 * signed-in user. Like the `/api/*` guard, a request without a session is refused here (401) before its
 * body is touched; bodies are streamed and limited to 1 MiB (413; hub messages are small).
 *
 * WebSocket upgrades do not pass through this handler: the BFF refuses an upgrade on any path without
 * WebSocket hooks (server/plugins/websocketServer.ts), so a hub client that reaches `/hubs/` through the
 * BFF fails its WebSocket attempt at once and falls back to Server-Sent Events / long polling through this
 * route. The reverse proxy routes `/hubs/` WebSockets to the backend directly
 * (docs/guide/PRODUCTION_AND_STAGING_GUIDE.md).
 */
export default defineEventHandler(async (event) => {
  const safePath = sanitizeProxyPath(event.context.params?.path)
  if (safePath === null) throw createError({ statusCode: 400, statusMessage: 'Invalid hub path.' })
  // The hub needs a signed-in user (MaintenanceOperations); refuse anonymous calls before reading anything.
  await getAuthenticatedUser(event, true)
  const target = `${backendBaseUrl()}/hubs/${safePath}${getRequestURL(event).search}`
  const headers = await backendAuthHeaders(event)
  delete event.node.req.headers.cookie
  delete event.node.req.headers['x-organization-id']
  // No response time limit: a SignalR long-polling request waits for messages by design.
  return proxyWithBodyLimit(event, target, { headers, maxBodyBytes: BODY_LIMITS.hub })
})
