import type { H3Event } from 'h3'
import { createError } from 'h3'
import type { MaintenanceTicket } from './ticketsStore'
import { backendBaseUrl } from './backendBaseUrl'
import { cacheBackendTicket, loadTicketsForCaller, ticketCallerFor } from './ticketAccess'
import { asFetchError, backendErrorMessage } from '../../app/utils/fetchError'

/**
 * Tickets a page at a time: `GET /api/tickets/page` -> backend `GET /api/v1/tickets?limit=...`
 * (`TicketPageDto`: filters, sort, keyset cursor and counts per status in SQL), each ticket merged with
 * the BFF cache like the full list. An older backend that ignores `limit` (answers the whole array) is
 * paged here over the caller's full list with the same contract and an offset cursor.
 */

export const TICKET_PAGE_SIZE = 50
export const TICKET_MAX_PAGE_SIZE = 200
export const TICKET_SORTS = ['lifecycle', 'created', 'priority', 'sla', 'title'] as const
export type TicketSort = typeof TICKET_SORTS[number]

export interface TicketPageQuery {
  limit: number
  cursor?: string
  status?: string
  priority?: string
  group?: string
  q?: string
  sort: TicketSort
  dir: 'asc' | 'desc'
}

export interface TicketPage {
  items: MaintenanceTicket[]
  nextCursor: string | null
  total: number
  /** Tickets per status over the filter without the status (kanban headers). */
  countsByStatus: Record<string, number>
  pagedBy: 'backend' | 'bff'
}

const OFFSET_CURSOR_PREFIX = 'bff.'
const LIFECYCLE_RANK: Record<string, number> = { Open: 1, InProgress: 2, Pending: 3, Resolved: 4, Closed: 5 }
const PRIORITY_RANK: Record<string, number> = { Critical: 1, High: 2, Medium: 3, Low: 4 }
/** Undated tickets sort after every dated one (the backend's 2200-01-01). */
const NO_SLA_DUE = Date.UTC(2200, 0, 1)

const text = (value: unknown) => (typeof value === 'string' && value.trim() ? value.trim() : undefined)
const facet = (value: unknown) => {
  const v = text(value)
  return v && v.toLowerCase() !== 'all' ? v : undefined
}

export function parseTicketPageQuery(query: Record<string, unknown>): TicketPageQuery {
  return {
    limit: Math.min(TICKET_MAX_PAGE_SIZE, Math.max(1, Math.floor(Number(query.limit) || TICKET_PAGE_SIZE))),
    cursor: text(query.cursor),
    status: facet(query.status),
    priority: facet(query.priority),
    group: facet(query.group),
    q: text(query.q)?.slice(0, 200),
    sort: (TICKET_SORTS as readonly string[]).includes(String(query.sort)) ? query.sort as TicketSort : 'lifecycle',
    dir: query.dir === 'desc' ? 'desc' : 'asc'
  }
}

function sortKey(t: MaintenanceTicket, sort: TicketSort): number | string {
  switch (sort) {
    case 'created': return new Date(t.createdAt).getTime() || 0
    case 'priority': return PRIORITY_RANK[t.priority] ?? 9
    case 'sla': return t.slaDueAt ? new Date(t.slaDueAt).getTime() : NO_SLA_DUE
    case 'title': return t.title || ''
    default: return LIFECYCLE_RANK[t.status] ?? 9
  }
}

/** Filters, counts and sorts like the backend (ties newest first, then id); exported for tests. */
export function pageTickets(tickets: MaintenanceTicket[], query: TicketPageQuery, offset: number): Omit<TicketPage, 'pagedBy'> {
  const q = query.q?.toLowerCase()
  const withoutStatus = tickets.filter(t =>
    (!query.priority || t.priority?.toLowerCase() === query.priority.toLowerCase()) &&
    (!query.group || t.groupId === query.group) &&
    (!q || [t.ticketNumber, t.title, t.description, t.assignedTechnicianName, t.responsibleDepartment, t.stationName]
      .some(v => typeof v === 'string' && v.toLowerCase().includes(q))))
  const filtered = query.status ? withoutStatus.filter(t => t.status?.toLowerCase() === query.status!.toLowerCase()) : withoutStatus
  const sign = query.dir === 'desc' ? -1 : 1
  const sorted = [...filtered].sort((a, b) => {
    const x = sortKey(a, query.sort)
    const y = sortKey(b, query.sort)
    const primary = typeof x === 'number' && typeof y === 'number' ? x - y : String(x).localeCompare(String(y))
    if (primary) return sign * primary
    const newer = (new Date(b.createdAt).getTime() || 0) - (new Date(a.createdAt).getTime() || 0)
    return newer || (a.id < b.id ? 1 : a.id > b.id ? -1 : 0)
  })
  const countsByStatus: Record<string, number> = {}
  for (const t of withoutStatus) countsByStatus[t.status] = (countsByStatus[t.status] ?? 0) + 1
  const end = offset + query.limit
  return {
    items: sorted.slice(offset, end),
    nextCursor: end < sorted.length ? `${OFFSET_CURSOR_PREFIX}${end}` : null,
    total: filtered.length,
    countsByStatus
  }
}

interface BackendTicketPage {
  items: unknown[]
  nextCursor?: string | null
  total: number
  countsByStatus?: Record<string, number>
}

export async function loadTicketPage(event: H3Event, query: TicketPageQuery): Promise<TicketPage> {
  const caller = await ticketCallerFor(event)
  if (!query.cursor?.startsWith(OFFSET_CURSOR_PREFIX)) {
    let res: unknown
    try {
      res = await $fetch<unknown>(`${backendBaseUrl()}/api/v1/tickets`, {
        headers: caller.headers,
        query: {
          limit: query.limit,
          cursor: query.cursor,
          status: query.status,
          priority: query.priority,
          group: query.group,
          q: query.q,
          sort: query.sort,
          dir: query.dir
        }
      })
    } catch (caught) {
      const err = asFetchError(caught)
      const status = Number(err.response?.status || err.statusCode || err.status) || 0
      if (status >= 400 && status < 500) {
        throw createError({ statusCode: status, statusMessage: backendErrorMessage(err.data, 'The backend refused the ticket list.') })
      }
      throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is unavailable.' })
    }
    if (res && !Array.isArray(res) && Array.isArray((res as BackendTicketPage).items)) {
      const page = res as BackendTicketPage
      return {
        items: page.items.map(raw => cacheBackendTicket(caller, raw)),
        nextCursor: page.nextCursor ?? null,
        total: page.total,
        countsByStatus: page.countsByStatus ?? {},
        pagedBy: 'backend'
      }
    }
  }
  // An older backend (whole array) or a BFF cursor: page the caller's full list here.
  const offset = query.cursor ? Number(query.cursor.slice(OFFSET_CURSOR_PREFIX.length)) : 0
  if (!Number.isInteger(offset) || offset < 0) throw createError({ statusCode: 400, statusMessage: 'The cursor is not valid.' })
  const { tickets } = await loadTicketsForCaller(caller)
  return { ...pageTickets(tickets, query, offset), pagedBy: 'bff' }
}
