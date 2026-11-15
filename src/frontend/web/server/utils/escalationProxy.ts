import type { H3Event } from 'h3'
import { createError, getMethod, getQuery, readBody } from 'h3'
import { backendFetch } from './backendFetch'

const GUID = '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}'

/**
 * Escalation routes the BFF forwards to the backend's `/api/v1/escalations` as the signed-in user (the backend
 * decides tenancy and RBAC: reads need a session, matrix writes `EscalationMatrixManagement`, ticket escalation
 * `MaintenanceOperations`). Anything else is a 404.
 */
export const ESCALATION_ROUTES: ReadonlyArray<{ method: 'GET' | 'POST' | 'PUT'; pattern: RegExp }> = [
  { method: 'GET', pattern: /^matrix$/ },
  { method: 'PUT', pattern: /^matrix$/ },
  { method: 'POST', pattern: /^matrix\/validate$/ },
  { method: 'POST', pattern: /^matrix\/preview$/ },
  { method: 'GET', pattern: /^matrix\/versions$/ },
  { method: 'GET', pattern: /^matrix\/versions\/\d{1,9}$/ },
  { method: 'POST', pattern: /^matrix\/versions\/\d{1,9}\/restore$/ },
  { method: 'GET', pattern: /^directory$/ },
  { method: 'GET', pattern: /^overview$/ },
  { method: 'GET', pattern: new RegExp(`^tickets/${GUID}$`) },
  { method: 'POST', pattern: new RegExp(`^tickets/${GUID}/(escalate|deescalate)$`) }
]

/** Query parameters passed through (everything else is dropped). */
const FORWARDED_QUERY = ['organizationId', 'days'] as const

export function isEscalationRoute(method: string, path: string): boolean {
  return ESCALATION_ROUTES.some(r => r.method === method && r.pattern.test(path))
}

export async function forwardEscalation(event: H3Event, path: string): Promise<unknown> {
  const method = getMethod(event).toUpperCase()
  if (!isEscalationRoute(method, path)) {
    throw createError({ statusCode: 404, statusMessage: 'Unknown escalation route.' })
  }
  const raw = getQuery(event)
  const query: Record<string, string> = {}
  for (const key of FORWARDED_QUERY) {
    const value = raw[key]
    if (typeof value === 'string' && value.length > 0 && value.length <= 128) query[key] = value
  }
  const body = method === 'GET' ? undefined : ((await readBody(event)) ?? {})
  return backendFetch(event, `escalations/${path}`, { method: method as 'GET' | 'POST' | 'PUT', body, query })
}
