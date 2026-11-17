import type { H3Event } from 'h3'
import { createError, getRouterParam, readBody } from 'h3'
import { requirePolicy } from './authz'
import { backendFetch } from './backendFetch'

/**
 * PKI administration as the caller (`/api/pki/*` → backend `api/v1/certificatemanagement`, policy
 * ItAdministration on both sides; writes to global trust - the trust store and the Heimdall CA - also
 * need SystemAdministration on both sides, see {@link requirePkiTrustAdmin}). The BFF checks the policy
 * first, so a caller without it never reaches the backend, validates the input with the same rules as
 * the browser (`app/utils/pki.ts`), and keeps the backend's refusals (400 with a reason, 404) as they
 * are. PKI state lives in the backend only (`trusted_ca_certificates`, `client_certificates`); nothing
 * is cached here.
 */

const BASE = 'certificatemanagement'
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

/** 403 unless the caller holds ItAdministration (with the AdminRoleDelegation rule); returns the caller. */
export function requirePkiAdmin(event: H3Event) {
  return requirePolicy(event, 'ItAdministration')
}

/**
 * 403 unless the caller holds SystemAdministration: global trust (trust-store import / disable / enable /
 * delete, the Heimdall CA's self-signed root, subordinate CSR and completion, root CA import) is for
 * platform administrators only. The backend's actions require it on top of the controller's
 * ItAdministration, which {@link pkiBackend} checks as well.
 */
export function requirePkiTrustAdmin(event: H3Event) {
  return requirePolicy(event, 'SystemAdministration')
}

/** Calls `certificatemanagement/<path>` as the caller after the policy check. */
export async function pkiBackend<T = unknown>(
  event: H3Event,
  path: string,
  options: Parameters<typeof backendFetch>[2] = {}
): Promise<T> {
  await requirePkiAdmin(event)
  return backendFetch<T>(event, path ? `${BASE}/${path}` : BASE, options)
}

/** The `:id` route parameter as a GUID, or 400. */
export function pkiRouteId(event: H3Event): string {
  const id = getRouterParam(event, 'id') || ''
  if (!GUID.test(id)) throw createError({ statusCode: 400, statusMessage: 'The id must be a GUID.' })
  return id
}

/** The JSON body, `{}` when empty or unreadable. */
export async function pkiBody(event: H3Event): Promise<Record<string, any>> {
  const body = await readBody(event).catch(() => ({}))
  return body && typeof body === 'object' ? body : {}
}

/** 400 with `problem` when it is set. */
export function refuse(problem: string | null): void {
  if (problem) throw createError({ statusCode: 400, statusMessage: problem })
}
