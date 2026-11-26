/**
 * The Tickets page keeps its view in the URL, so Back from a ticket, a reload or a shared link
 * returns to the same board (Vue-free, unit-tested):
 *
 *   ?view=kanban|resolved   (list is the default and is left out)
 *   ?q=<text>               the search box of the list and the kanban board
 *   ?tag=<tag>              repeated, the selected tag chips
 *   ?metric=<key>           the metric tile filter (open, critical, pending, escalated, overdue, resolved, sla)
 *   ?split=1                the list's side panel mode
 *   ?ticketId=<id>          the ticket open in the side panel (see deepLinkQueries)
 *
 * `?query=` stays the deep-link text filter of the launcher and the search page (a removable chip);
 * `?q=` is what the user types on the page.
 */

import { queryText } from './deepLinkQueries'

export type TicketsViewMode = 'list' | 'kanban' | 'resolved'
export type TicketsMetricFilter = 'open' | 'critical' | 'pending' | 'escalated' | 'overdue' | 'resolved' | 'sla'

const VIEWS: readonly TicketsViewMode[] = ['list', 'kanban', 'resolved']
const METRICS: readonly TicketsMetricFilter[] = ['open', 'critical', 'pending', 'escalated', 'overdue', 'resolved', 'sla']

export interface TicketsViewState {
  view: TicketsViewMode
  search: string
  tags: string[]
  metric: TicketsMetricFilter | null
  split: boolean
}

type QueryValue = string | null | undefined | Array<string | null>
type QueryRecord = Record<string, QueryValue>

const list = (value: unknown): string[] => {
  const values = Array.isArray(value) ? value : [value]
  return values.filter((v): v is string => typeof v === 'string' && v.trim() !== '').map(v => v.trim())
}

/** The view state a URL asks for; unknown values fall back to the defaults. */
export function parseTicketsViewState(query: Record<string, unknown> | null | undefined): TicketsViewState {
  const q = query || {}
  const view = queryText(q.view) as TicketsViewMode
  const metric = queryText(q.metric) as TicketsMetricFilter
  return {
    view: VIEWS.includes(view) ? view : 'list',
    search: typeof q.q === 'string' ? q.q : queryText(q.q),
    tags: [...new Set(list(q.tag))],
    metric: METRICS.includes(metric) ? metric : null,
    split: queryText(q.split) === '1' || queryText(q.split) === 'true'
  }
}

/**
 * The URL query for a view state: the page's own keys are replaced (defaults left out), every other key
 * (deep-link filters, `ticketId`) is kept as it is.
 */
export function ticketsViewQuery(state: TicketsViewState, current: Record<string, unknown> = {}): QueryRecord {
  const next: QueryRecord = {}
  for (const [key, value] of Object.entries(current)) {
    if (['view', 'q', 'tag', 'metric', 'split'].includes(key)) continue
    next[key] = value as QueryValue
  }
  if (state.view !== 'list') next.view = state.view
  if (state.search.trim()) next.q = state.search
  if (state.tags.length === 1) next.tag = state.tags[0]
  else if (state.tags.length > 1) next.tag = [...state.tags]
  if (state.metric) next.metric = state.metric
  if (state.split) next.split = '1'
  return next
}

/** Same query (order of keys ignored, a single value equal to a one-element list). */
export function sameQuery(a: Record<string, unknown>, b: Record<string, unknown>): boolean {
  const norm = (q: Record<string, unknown>) => {
    const out: Record<string, string> = {}
    for (const [k, v] of Object.entries(q)) {
      if (v === undefined || v === null) continue
      out[k] = JSON.stringify(Array.isArray(v) ? v : [v])
    }
    return out
  }
  const left = norm(a)
  const right = norm(b)
  const keys = new Set([...Object.keys(left), ...Object.keys(right)])
  for (const key of keys) if (left[key] !== right[key]) return false
  return true
}
