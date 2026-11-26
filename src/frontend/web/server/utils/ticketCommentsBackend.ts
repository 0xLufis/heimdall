import { createError } from 'h3'
import { backendBaseUrl } from './backendBaseUrl'
import { backendRequest } from './backendFetch'
import type { TicketCaller } from './ticketAccess'
import type { MaintenanceTicket, StateTransitionMeta, TicketComment } from './ticketsStore'
import { asFetchError } from '../../app/utils/fetchError'
import { BACKEND_FETCH_TIMEOUT_MS } from './backendError'

/**
 * Ticket comments are stored by the backend (`GET/POST /api/v1/tickets/{id}/comments`, author = the
 * signed-in caller) and read as the caller. The BFF cache only decorates a backend comment with what
 * the backend has no column for (the author's user id, a status transition, attachment links) and
 * keeps its own status-transition notes (`authorUserId: 'system'`, empty content), which mirror the
 * backend's change history. BFF-only tickets (non-GUID ids, dev / demo) keep their comments locally.
 */

/** Backend `TicketCommentDto` → BFF comment. */
export function fromBackendComment(raw: any, ticketId: string): TicketComment {
  return {
    id: String(raw?.id ?? raw?.Id ?? ''),
    ticketId: String(raw?.ticketId ?? raw?.TicketId ?? ticketId),
    authorUserId: '',
    authorName: String(raw?.author ?? raw?.Author ?? ''),
    content: String(raw?.content ?? raw?.Content ?? ''),
    createdAt: String(raw?.createdAt ?? raw?.CreatedAt ?? new Date().toISOString())
  }
}

/**
 * Text the backend stores for a comment (it needs content): a pure transition note or an
 * attachment-only comment gets a readable line.
 */
export function backendCommentContent(content: unknown, transition?: StateTransitionMeta, attachments?: Array<{ fileName?: string }>): string {
  const text = typeof content === 'string' ? content.trim() : ''
  if (text) return text
  if (transition) return `Status ${transition.fromStatus} → ${transition.toStatus}${transition.reason ? `: ${transition.reason}` : ''}`
  if (attachments?.length) return `Attached ${attachments.map(a => a.fileName || 'file').join(', ')}`
  return ''
}

/**
 * The ticket's comments: the backend's list (truth for content and author) with the cached
 * decorations of the same ids, plus the cached system transition notes; oldest first.
 */
export function mergeTicketComments(backend: TicketComment[], cached: TicketComment[]): TicketComment[] {
  const decorations = new Map(cached.map(c => [c.id, c]))
  const backendIds = new Set(backend.map(c => c.id))
  const merged = backend.map((c) => {
    const d = decorations.get(c.id)
    return d
      ? { ...c, authorUserId: d.authorUserId || c.authorUserId, ...(d.transition ? { transition: d.transition } : {}), ...(d.attachments ? { attachments: d.attachments } : {}) }
      : c
  })
  const systemNotes = cached.filter(c => !backendIds.has(c.id) && c.authorUserId === 'system' && !!c.transition)
  return [...merged, ...systemNotes].sort((a, b) => (Date.parse(a.createdAt) || 0) - (Date.parse(b.createdAt) || 0))
}

/** The backend's comments of a ticket as the caller; null when the backend cannot be reached (callers keep the cache). */
export async function fetchBackendComments(caller: TicketCaller, ticketId: string): Promise<TicketComment[] | null> {
  try {
    const raw = await $fetch<unknown>(`${backendBaseUrl()}/api/v1/tickets/${encodeURIComponent(ticketId)}/comments`, { headers: caller.headers, timeout: BACKEND_FETCH_TIMEOUT_MS })
    return Array.isArray(raw) ? raw.map(r => fromBackendComment(r, ticketId)) : null
  } catch (caught) {
    const err = asFetchError(caught)
    const status = err?.response?.status ?? err?.statusCode
    if (status === 401 || status === 403 || status === 404) {
      throw createError({ statusCode: status, statusMessage: status === 404 ? `Ticket with ID '${ticketId}' not found` : 'The backend refused the comment read.' })
    }
    return null
  }
}

/** Adds a comment in the backend as the caller; failures map as every backend call's (`backendError`). */
export async function postBackendComment(caller: TicketCaller, ticketId: string, content: string): Promise<TicketComment> {
  const raw = await backendRequest<unknown>(undefined, `tickets/${encodeURIComponent(ticketId)}/comments`, caller.headers, {
    method: 'POST',
    body: { content },
    retry: 0,
    rejectedMessage: 'The backend rejected the comment.',
    unavailableMessage: 'The Heimdall backend is unavailable; the comment was not saved.'
  })
  return fromBackendComment(raw, ticketId)
}

/** Replaces the cached ticket's comments with the merged list (in place, so the cache follows the backend). */
export function applyBackendComments(ticket: MaintenanceTicket, backend: TicketComment[]): MaintenanceTicket {
  ticket.comments = mergeTicketComments(backend, ticket.comments ?? [])
  return ticket
}

const TICKET_STATUSES = new Set(['Open', 'InProgress', 'Pending', 'Resolved', 'Closed'])
/** How long after a status change its comment note may be posted. */
const TRANSITION_CLAIM_WINDOW_MS = 10 * 60 * 1000
/** Bound on remembered status changes (oldest dropped first). */
const MAX_PENDING_TRANSITIONS = 5000
const pendingTransitions = new Map<string, { fromStatus: string; toStatus: string; at: number }>()

/**
 * Remembers a status change the caller just made through `PATCH /api/tickets/{id}` (the backend accepted it), so the
 * transition note the web app posts right after it ({@link claimStatusTransition}) can be checked against it.
 */
export function recordStatusTransition(ticketId: string, userId: string, fromStatus: string, toStatus: string): void {
  const key = `${userId}\n${ticketId}`
  pendingTransitions.delete(key)
  pendingTransitions.set(key, { fromStatus, toStatus, at: Date.now() })
  while (pendingTransitions.size > MAX_PENDING_TRANSITIONS) {
    const oldest = pendingTransitions.keys().next().value
    if (oldest === undefined) break
    pendingTransitions.delete(oldest)
  }
}

/**
 * The transition note a comment may carry (security review r10 D-4): only the status change this caller made on
 * this ticket in the last ten minutes, once, with the caller as actor. A `transition` from the body that does not
 * match one (another status, a forged `reason`, someone else's change) is dropped.
 */
export function claimStatusTransition(ticketId: string, userId: string, actor: string, claimed: unknown): StateTransitionMeta | undefined {
  if (!claimed || typeof claimed !== 'object') return undefined
  const { fromStatus, toStatus } = claimed as Record<string, unknown>
  if (typeof fromStatus !== 'string' || typeof toStatus !== 'string' || !TICKET_STATUSES.has(fromStatus) || !TICKET_STATUSES.has(toStatus)) return undefined
  const key = `${userId}\n${ticketId}`
  const pending = pendingTransitions.get(key)
  if (!pending || Date.now() - pending.at > TRANSITION_CLAIM_WINDOW_MS) return undefined
  if (pending.fromStatus !== fromStatus || pending.toStatus !== toStatus) return undefined
  pendingTransitions.delete(key)
  return { fromStatus, toStatus, actor } as StateTransitionMeta
}

/** Forgets every remembered status change (tests). */
export function resetPendingTransitions(): void {
  pendingTransitions.clear()
}
