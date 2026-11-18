import type { H3Event } from 'h3'
import { createError } from 'h3'
import { getAuthenticatedUser } from './authHelper'
import { backendAuthHeaders, sessionOrganizationId } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'
import { hasPlantWideAccess } from '../../shared/roles'
import {
  UNASSIGNED_ORGANIZATION,
  findCachedTicket,
  isGuid,
  listCachedTickets,
  mapBackendTicketToStore,
  upsertTicketInStore,
  type MaintenanceTicket,
  type TicketScope
} from './ticketsStore'

/**
 * Ticket reads for a request. The backend is the source of truth: it applies the tenant filter
 * (TenantScopeMiddleware) to the caller's session, so a ticket is only returned when the backend
 * returns it to this caller. The BFF cache (server/utils/ticketsStore.ts) adds what the backend
 * has no column for, and only answers alone for BFF-only tickets or while the backend is
 * unreachable - and then only from the partitions the caller's scope may see.
 */

/** The caller behind a ticket request: tenant scope plus the headers that make backend calls run as them. */
export interface TicketCaller {
  scope: TicketScope
  headers: Record<string, string>
}

/** The caller's scope: the session's active organisation; platform administrators and the plant director are unscoped (the backend's PlantWideAccess policy). */
export async function ticketScopeFor(event: H3Event): Promise<TicketScope> {
  const user = await getAuthenticatedUser(event)
  return {
    organizationId: await sessionOrganizationId(event),
    unscoped: hasPlantWideAccess(user?.role)
  }
}

export async function ticketCallerFor(event: H3Event): Promise<TicketCaller> {
  const [scope, headers] = await Promise.all([ticketScopeFor(event), backendAuthHeaders(event)])
  return { scope, headers }
}

/** Organisation a new cache entry gets when the backend did not say: the caller's, or unassigned (fails closed). */
export function fallbackOrganizationOf(caller: TicketCaller): string {
  return caller.scope.organizationId ?? UNASSIGNED_ORGANIZATION
}

function statusOf(err: unknown): number | undefined {
  const e = err as { response?: { status?: number }; statusCode?: number; status?: number } | undefined
  const status = e?.response?.status ?? e?.statusCode ?? e?.status
  return typeof status === 'number' ? status : undefined
}

/** 401 / 403 from the backend: the caller may not read tickets, so the cache must not answer either. */
function rethrowRefusal(err: unknown): void {
  const status = statusOf(err)
  if (status === 401 || status === 403) {
    throw createError({ statusCode: status, statusMessage: status === 401 ? 'Unauthorized' : 'Forbidden: the backend refused the ticket read.' })
  }
}

/**
 * How a ticket-list read may wait. A poll (the station kiosk asks every few seconds) bounds it and does not
 * retry: ofetch would repeat a failed GET at once, and the next poll asks again anyway.
 */
export interface BackendTicketListOptions {
  /** Milliseconds before the read is given up as unreachable (the cache answers then). */
  timeoutMs?: number
  /** Automatic retries of the GET; ofetch's default when not given. */
  retry?: number
  /**
   * Only this station's tickets (`stationId`, the machine id): the backend narrows the caller's list, so a kiosk poll
   * does not carry the tenant's whole list. The tenant filter applies as always; callers keep their own station check.
   */
  stationId?: string
}

/** The caller's tickets from the backend; `null` when it cannot be reached (or did not answer in time). */
export async function fetchBackendTickets(headers: Record<string, string>, options: BackendTicketListOptions = {}): Promise<unknown[] | null> {
  try {
    const res = await $fetch<unknown>(`${backendBaseUrl()}/api/v1/tickets`, {
      headers,
      ...(options.stationId ? { query: { stationId: options.stationId } } : {}),
      ...(options.timeoutMs !== undefined ? { timeout: options.timeoutMs } : {}),
      ...(options.retry !== undefined ? { retry: options.retry } : {})
    })
    return Array.isArray(res) ? res : null
  } catch (err) {
    rethrowRefusal(err)
    return null
  }
}

type BackendTicketRead = { kind: 'found'; raw: unknown } | { kind: 'not-found' } | { kind: 'unreachable' }

async function fetchBackendTicket(id: string, headers: Record<string, string>): Promise<BackendTicketRead> {
  try {
    const raw = await $fetch<{ id?: string; Id?: string } | null>(`${backendBaseUrl()}/api/v1/tickets/${encodeURIComponent(id)}`, { headers })
    return raw && (raw.id || raw.Id) ? { kind: 'found', raw } : { kind: 'not-found' }
  } catch (err) {
    rethrowRefusal(err)
    const status = statusOf(err)
    return status === 404 || status === 400 ? { kind: 'not-found' } : { kind: 'unreachable' }
  }
}

/** Caches a backend ticket for the caller and returns the merged copy. */
export function cacheBackendTicket(caller: TicketCaller, raw: unknown): MaintenanceTicket {
  return upsertTicketInStore(mapBackendTicketToStore(raw), fallbackOrganizationOf(caller))
}

export interface CallerTicketList {
  tickets: MaintenanceTicket[]
  /** False when the backend was unreachable and the list is the caller's last cached copy. */
  backendAvailable: boolean
}

/**
 * The tickets the caller may see: what the backend returns (merged with the cached BFF fields) plus
 * the caller's BFF-only tickets. Cached backend tickets the backend no longer returns are left out.
 */
export async function loadTicketsForCaller(caller: TicketCaller, options: BackendTicketListOptions = {}): Promise<CallerTicketList> {
  const raw = await fetchBackendTickets(caller.headers, options)
  if (raw === null) return { tickets: listCachedTickets(caller.scope), backendAvailable: false }

  const fromBackend = raw.map(r => cacheBackendTicket(caller, r))
  const seen = new Set(fromBackend.map(t => t.id))
  const bffOnly = listCachedTickets(caller.scope).filter(t => !isGuid(t.id) && !seen.has(t.id))
  return { tickets: [...fromBackend, ...bffOnly], backendAvailable: true }
}

/**
 * One ticket (by id or ticket number) if the caller may see it. Backend tickets are re-read as the
 * caller every time, so a cached copy never answers for a caller the backend would refuse; the cache
 * answers alone only for BFF-only tickets or while the backend is unreachable.
 */
export async function loadTicketForCaller(caller: TicketCaller, idOrNumber: string): Promise<MaintenanceTicket | undefined> {
  const cached = findCachedTicket(caller.scope, idOrNumber)
  const backendId = isGuid(idOrNumber) ? idOrNumber : (cached && isGuid(cached.id) ? cached.id : undefined)

  if (backendId) {
    const read = await fetchBackendTicket(backendId, caller.headers)
    if (read.kind === 'found') return cacheBackendTicket(caller, read.raw)
    if (read.kind === 'not-found') return undefined
    return findCachedTicket(caller.scope, backendId)
  }
  if (cached) return cached

  // A ticket number the cache has not seen yet: look for it in the caller's backend list.
  const list = await fetchBackendTickets(caller.headers)
  const match = list?.find(r => mapBackendTicketToStore(r).ticketNumber === idOrNumber)
  return match ? cacheBackendTicket(caller, match) : undefined
}

/** {@link loadTicketForCaller}, or 404 (the same answer whether the ticket is missing or another tenant's). */
export async function requireTicketForCaller(caller: TicketCaller, idOrNumber: string): Promise<MaintenanceTicket> {
  const ticket = await loadTicketForCaller(caller, idOrNumber)
  if (!ticket) throw createError({ statusCode: 404, statusMessage: `Ticket with ID '${idOrNumber}' not found` })
  return ticket
}
