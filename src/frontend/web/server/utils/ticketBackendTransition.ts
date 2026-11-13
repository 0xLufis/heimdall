import { createError } from 'h3'
import { backendBaseUrl } from './backendBaseUrl'
import type { MaintenanceTicket } from './ticketsStore'
import { cacheBackendTicket, type TicketCaller } from './ticketAccess'
import { asFetchError } from '../../app/utils/fetchError'

/** Outcome of a ticket transition the backend owns (auto-close, retract). */
export type BackendTransitionResult =
  | { kind: 'applied'; ticket: MaintenanceTicket }
  /** The backend does not know the ticket (a BFF-only ticket, e.g. from a token kiosk). */
  | { kind: 'not-found' }
  /** The backend could not be reached; the caller may fall back to the BFF store. */
  | { kind: 'unreachable' }

/**
 * Runs `POST /api/v1/tickets/{id}/{action}` as the caller and caches the ticket the backend returns
 * (in the caller's organisation when the backend does not name one).
 * The backend writes the change-history entry and the transition comment itself, so the BFF must
 * not add its own on this path (they would appear twice). Refusals other than 404 (401 / 403 /
 * 400) are passed on unchanged.
 */
export async function runBackendTicketTransition(
  ticketId: string,
  action: 'auto-close' | 'retract',
  body: Record<string, unknown>,
  caller: TicketCaller
): Promise<BackendTransitionResult> {
  let raw: any
  try {
    raw = await $fetch(`${backendBaseUrl()}/api/v1/tickets/${encodeURIComponent(ticketId)}/${action}` as string, {
      method: 'POST',
      headers: caller.headers,
      body
    })
  } catch (caught) {
    const err = asFetchError(caught)
    const status = err?.response?.status ?? err?.statusCode
    if (status === 404) return { kind: 'not-found' }
    if (typeof status === 'number' && status >= 400 && status < 500) {
      throw createError({ statusCode: status, statusMessage: err?.data?.message || err?.data?.Message || `Ticket ${action} refused by the backend` })
    }
    return { kind: 'unreachable' }
  }
  if (!raw || !(raw.id || raw.Id)) return { kind: 'unreachable' }
  return { kind: 'applied', ticket: cacheBackendTicket(caller, raw) }
}
