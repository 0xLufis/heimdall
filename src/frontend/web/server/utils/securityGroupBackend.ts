import type { H3Event } from 'h3'
import { createError, getHeader, getQuery } from 'h3'
import { sanitizeProxyPath } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'
import { asFetchError } from '../../app/utils/fetchError'

/**
 * Security-group mappings and outside-IT automation API keys live in the backend
 * (`/api/v1/SecurityGroupMapping`, `/api/v1/automation-api-keys`, `/api/v1/automation/security-groups`).
 * The BFF keeps no copy: the session routes call the backend as the administrator (`backendFetch`),
 * the automation routes forward only the presented automation key.
 */

/** The fields of the backend's `SecurityGroupMappingWriteDto`; everything else in a request is dropped. */
export function toMappingWriteDto(body: unknown): Record<string, unknown> {
  const b = body && typeof body === 'object' ? body as Record<string, unknown> : {}
  const text = (v: unknown) => (typeof v === 'string' && v.trim() ? v.trim() : null)
  return {
    identityProvider: text(b.identityProvider) ?? 'EntraID',
    groupIdentifier: text(b.groupIdentifier) ?? '',
    displayName: text(b.displayName) ?? '',
    mappedRole: text(b.mappedRole) ?? '',
    organizationId: text(b.organizationId),
    isEnabled: b.isEnabled !== false,
    sourceTicketId: text(b.sourceTicketId) ?? text(b.ticketId),
    sourceSystem: text(b.sourceSystem),
    requestedBy: text(b.requestedBy),
    approvedBy: text(b.approvedBy),
    reason: text(b.reason)
  }
}

/** The fields of `SecurityGroupMappingPatchDto` (automation PATCH); absent fields stay absent. */
export function toMappingPatchDto(body: unknown): Record<string, unknown> {
  const b = body && typeof body === 'object' ? body as Record<string, unknown> : {}
  const out: Record<string, unknown> = {}
  for (const key of ['displayName', 'mappedRole', 'isEnabled', 'sourceTicketId', 'ticketId', 'sourceSystem', 'requestedBy', 'approvedBy', 'reason']) {
    if (b[key] !== undefined) out[key] = b[key]
  }
  return out
}

/** The automation key the caller presented (`X-API-Key`, `Authorization: Bearer`, `X-Extension-Key`), or null. */
export function presentedAutomationKey(event: H3Event): string | null {
  const direct = getHeader(event, 'x-api-key') || getHeader(event, 'x-extension-key')
  if (direct?.trim()) return direct.trim()
  const authorization = getHeader(event, 'authorization')
  if (authorization?.toLowerCase().startsWith('bearer ')) return authorization.slice(7).trim() || null
  return null
}

/**
 * Forwards an automation call to `/api/v1/automation/security-groups/{path}` with the presented key
 * as `X-Api-Key` and nothing else (no session bearer, cookie or tenant header): the backend
 * authenticates the key, applies its scopes and its organisation. 401 without a key; backend
 * refusals keep their status, an unreachable backend is 502.
 */
export async function automationBackendFetch<T = unknown>(
  event: H3Event,
  path: string,
  options: { method?: 'GET' | 'POST' | 'PATCH' | 'DELETE'; body?: unknown } = {}
): Promise<T> {
  const key = presentedAutomationKey(event)
  if (!key) {
    throw createError({ statusCode: 401, statusMessage: 'Unauthorized: an automation API key is required (X-API-Key header).' })
  }
  const safePath = sanitizeProxyPath(path)
  if (safePath === null) throw createError({ statusCode: 400, statusMessage: 'Invalid backend path.' })

  const query = options.method && options.method !== 'GET' ? undefined : getQuery(event)
  try {
    return await $fetch<T>(`${backendBaseUrl()}/api/v1/automation/security-groups/${safePath}`, {
      method: options.method || 'GET',
      body: options.body as any,
      query,
      headers: { 'X-Api-Key': key },
      redirect: 'manual',
      timeout: 10000
    })
  } catch (caught) {
    const err = asFetchError(caught)
    const statusCode = err?.response?.status || err?.statusCode
    if (statusCode && statusCode < 500) {
      throw createError({ statusCode, statusMessage: err?.data?.message || err?.data?.title || 'The backend refused the automation call.', data: err?.data })
    }
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is currently unavailable.' })
  }
}
