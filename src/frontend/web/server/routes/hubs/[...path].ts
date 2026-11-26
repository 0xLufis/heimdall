import { defineEventHandler } from 'h3'
import { BODY_LIMITS } from '../../utils/requestBodyLimit'
import { passThroughToBackend } from '../../utils/backendPassThrough'

/**
 * Same-origin SignalR endpoint (`/hubs/*` -> backend `/hubs/*`) for the HTTP legs of a hub connection: negotiate,
 * Server-Sent Events and long polling. Like `/api/v1/**` (server/utils/backendPassThrough.ts), the browser's request
 * goes through unchanged with its httpOnly session cookie, which the backend validates itself; the backend's
 * cross-site request guard checks every `/hubs` request (same origin or an allowed origin) and the MaintenanceHub
 * requires a signed-in user (`MaintenanceOperations`). The BFF adds no credential. Bodies are streamed and limited
 * to 1 MiB (413; hub messages are small); no response time limit, because a long-polling request waits for messages
 * by design.
 *
 * WebSocket upgrades do not pass through this handler: the BFF refuses an upgrade on any path without WebSocket
 * hooks (server/plugins/websocketServer.ts), so a hub client that reaches `/hubs/` through the BFF fails its
 * WebSocket attempt at once and falls back to Server-Sent Events / long polling through this route. The reverse
 * proxy routes `/hubs/` WebSockets to the backend directly (docs/guide/PRODUCTION_AND_STAGING_GUIDE.md).
 */
export default defineEventHandler(event =>
  passThroughToBackend(event, 'hubs', event.context.params?.path, { maxBodyBytes: BODY_LIMITS.hub, label: 'hubs' })
)
