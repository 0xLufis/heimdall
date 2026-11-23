import type { H3Event } from 'h3'
import { createError, getMethod } from 'h3'
import { proxyToBackend } from './backendProxy'
import { requirePolicy } from './authz'
import type { PolicyName } from '../../shared/roles'

/**
 * Pass-through of the task tracking API (ticket task links, the native task board, tracker
 * connections) to the backend, as the caller: `proxyToBackend` sends the session bearer and the
 * session's organisation (`backendAuthHeaders`), never client-supplied tenant headers. Only the
 * listed method / path pairs are forwarded (anything else is a 404 without a backend call); writes
 * are checked against the same policy the backend enforces, so a missing role fails here first.
 */
export const GUID = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}'
const GUID_RE = new RegExp(`^${GUID}$`, 'i')

export interface TaskTrackingRoute {
  method: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'
  pattern: RegExp
  /** Policy a write needs; reads only need a session (checked by the API guard). */
  policy?: PolicyName
}

const r = (method: TaskTrackingRoute['method'], path: string, policy?: PolicyName): TaskTrackingRoute =>
  ({ method, pattern: new RegExp(`^${path}$`, 'i'), policy })

/** `/api/tickets/{id}/task-links/...` -> backend `tickets/{id}/task-links/...`. */
export const TICKET_TASK_LINK_ROUTES: TaskTrackingRoute[] = [
  r('GET', ''),
  r('POST', '', 'MaintenanceOperations'),
  r('POST', 'create', 'MaintenanceOperations'),
  r('POST', 'refresh', 'MaintenanceOperations'),
  r('PATCH', GUID, 'MaintenanceOperations'),
  r('DELETE', GUID, 'MaintenanceOperations'),
  r('POST', `${GUID}/refresh`, 'MaintenanceOperations')
]

/** A board task key (`TASK-000012`): blockers may be named by key as well as by id. */
const TASK_KEY = 'TASK-\\d+'

/**
 * `/api/tasks/...` -> backend `tasks/...` (native task board): tasks, the organisational overview, mention picker
 * candidates, dependencies (blockers) and comments. Query strings (filters, `scope`, `q` ...) pass through unchanged.
 */
export const TASK_BOARD_ROUTES: TaskTrackingRoute[] = [
  r('GET', ''),
  r('POST', '', 'MaintenanceOperations'),
  r('GET', 'overview'),
  r('GET', 'mention-targets'),
  r('GET', GUID),
  r('PUT', GUID, 'MaintenanceOperations'),
  r('POST', `${GUID}/move`, 'MaintenanceOperations'),
  r('DELETE', GUID, 'MaintenanceOperations'),
  r('POST', `${GUID}/blockers`, 'MaintenanceOperations'),
  r('DELETE', `${GUID}/blockers/(?:${GUID}|${TASK_KEY})`, 'MaintenanceOperations'),
  r('GET', `${GUID}/comments`),
  r('POST', `${GUID}/comments`, 'MaintenanceOperations'),
  r('PUT', `${GUID}/comments/${GUID}`, 'MaintenanceOperations'),
  r('DELETE', `${GUID}/comments/${GUID}`, 'MaintenanceOperations')
]

/** `/api/integrations/task-trackers/...` -> backend `integrations/task-trackers/...` (connections). */
export const TRACKER_CONNECTION_ROUTES: TaskTrackingRoute[] = [
  r('GET', ''),
  r('POST', '', 'FunctionalSettingsManagement'),
  r('GET', GUID),
  r('PUT', GUID, 'FunctionalSettingsManagement'),
  r('DELETE', GUID, 'FunctionalSettingsManagement'),
  r('POST', `${GUID}/test`, 'FunctionalSettingsManagement'),
  r('POST', `${GUID}/webhook-secret`, 'FunctionalSettingsManagement')
]

/** The catch-all parameter as a clean relative path (no leading / trailing slashes). */
export function routePath(raw: unknown): string {
  return (Array.isArray(raw) ? raw.join('/') : typeof raw === 'string' ? raw : '').replace(/^\/+|\/+$/g, '')
}

export function isGuidString(value: unknown): value is string {
  return typeof value === 'string' && GUID_RE.test(value)
}

/** Forwards an allowed route to `${backend}/api/${prefix}/${path}`; 404 for anything else. */
export async function forwardTaskTracking(
  event: H3Event,
  routes: TaskTrackingRoute[],
  prefix: string,
  path: string,
  label: string
) {
  const method = getMethod(event)
  const route = routes.find(x => x.method === method && x.pattern.test(path))
  if (!route) throw createError({ statusCode: 404, statusMessage: `Unknown route: ${method} ${path || '/'}` })
  if (route.policy) await requirePolicy(event, route.policy)
  return proxyToBackend(event, prefix, path, label)
}

/** Ticket task links of a backend ticket (GUID); BFF-only tickets have none. */
export async function forwardTicketTaskLinks(event: H3Event, path: string) {
  const id = event.context.params?.id
  if (!isGuidString(id)) {
    throw createError({ statusCode: 404, statusMessage: 'Task links exist only for tickets stored in the backend.' })
  }
  return forwardTaskTracking(event, TICKET_TASK_LINK_ROUTES, `v1/tickets/${id.toLowerCase()}/task-links`, path, 'TaskLinksProxy')
}
