// The BFF's ticket store shape: the summary is built from the tickets loadTicketsForCaller returns.
import type { MaintenanceTicket } from './ticketsStore'
import type { DashboardController, DashboardControllerSummary, DashboardStationRow, DashboardTicketRow, DashboardTicketSummary, DashboardTrendDay } from '../../app/types/dashboard'
import { DEFAULT_TIME_ZONE, dayKeyIn, lastDayKeys } from '../../shared/timeZones'

export type { DashboardController, DashboardControllerSummary, DashboardStationRow, DashboardTicketRow, DashboardTicketSummary, DashboardTrendDay }

/**
 * The operations dashboard (`GET /api/dashboard/summary`): what needs a maintenance lead's attention now,
 * computed from the caller's own tickets, controllers and spares. Pure functions here (tested); the route
 * loads the data as the caller.
 */

/** A controller that has not reported for this long counts as offline (backend dashboard: 5 minutes). */
export const CONTROLLER_OFFLINE_AFTER_MS = 5 * 60_000
/** "Due soon": SLA ends within this window. */
export const SLA_DUE_SOON_MS = 60 * 60_000
export const ATTENTION_LIMIT = 8
export const LIST_LIMIT = 6
export const TREND_DAYS = 7

const PRIORITY_RANK: Record<string, number> = { Critical: 0, High: 1, Medium: 2, Low: 3 }
const DONE = new Set(['Resolved', 'Closed'])

const time = (value: string | null | undefined): number | null => {
  if (!value) return null
  const t = new Date(value).getTime()
  return Number.isFinite(t) ? t : null
}

/** No technician: an empty id, or the placeholder "Unassigned" (the BFF and older ticket copies use both). */
const isUnassigned = (t: MaintenanceTicket) => {
  const id = (t.assignedTechnicianId || '').trim().toLowerCase()
  return !id || id === 'unassigned'
}

function toRow(t: MaintenanceTicket, now: number): DashboardTicketRow {
  const due = time(t.slaDueAt)
  const assignee = isUnassigned(t) ? null : (t.assignedTechnicianName || t.assignedTechnicianId || null)
  return {
    id: t.id,
    ticketNumber: t.ticketNumber,
    title: t.title,
    status: t.status,
    priority: t.priority,
    stationId: t.stationId || null,
    stationName: t.stationName || null,
    isLineStop: !!t.isLineStop,
    isEscalated: !!t.isEscalated,
    assignee,
    createdAt: t.createdAt,
    slaDueAt: t.slaDueAt || null,
    slaRemainingMs: due === null ? null : due - now
  }
}

/**
 * Urgency order of open tickets: line stops first, then breached SLAs (longest overdue first), then by
 * priority, then by SLA end (no SLA last), then oldest first.
 */
export function compareUrgency(a: DashboardTicketRow, b: DashboardTicketRow): number {
  if (a.isLineStop !== b.isLineStop) return a.isLineStop ? -1 : 1
  const aBreached = a.slaRemainingMs !== null && a.slaRemainingMs < 0
  const bBreached = b.slaRemainingMs !== null && b.slaRemainingMs < 0
  if (aBreached !== bBreached) return aBreached ? -1 : 1
  const rank = (PRIORITY_RANK[a.priority] ?? 9) - (PRIORITY_RANK[b.priority] ?? 9)
  if (rank) return rank
  const aDue = a.slaRemainingMs ?? Number.POSITIVE_INFINITY
  const bDue = b.slaRemainingMs ?? Number.POSITIVE_INFINITY
  if (aDue !== bDue) return aDue < bDue ? -1 : 1
  return (time(a.createdAt) ?? 0) - (time(b.createdAt) ?? 0)
}

/** Whether `t` is assigned to the caller: by user id, or by name (backend tickets carry the technician's name). */
export function isAssignedTo(t: MaintenanceTicket, me: { id?: string | null; name?: string | null }): boolean {
  if (isUnassigned(t)) return false
  const who = [t.assignedTechnicianId, t.assignedTechnicianName].map(v => (v || '').trim().toLowerCase()).filter(Boolean)
  const mine = [me.id, me.name].map(v => (v || '').trim().toLowerCase()).filter(Boolean)
  return who.some(v => mine.includes(v))
}

/** The ticket summary plus the IANA time zone its trend days are calendar days of. */
export type ZonedDashboardTicketSummary = DashboardTicketSummary & { timeZone: string }

export function summarizeTickets(
  tickets: MaintenanceTicket[],
  me: { id?: string | null; name?: string | null },
  now = Date.now(),
  timeZone: string = DEFAULT_TIME_ZONE
): ZonedDashboardTicketSummary {
  const open = tickets.filter(t => !DONE.has(t.status))
  const rows = open.map(t => toRow(t, now)).sort(compareUrgency)
  const mine = open.filter(t => isAssignedTo(t, me)).map(t => toRow(t, now)).sort(compareUrgency)

  // Stations with open tickets, worst first (line stops, then count, then priority).
  const stations = new Map<string, DashboardStationRow>()
  for (const row of rows) {
    const key = row.stationId || row.stationName
    if (!key) continue
    const s = stations.get(key) ?? {
      stationId: row.stationId || key,
      stationName: row.stationName || key,
      openTickets: 0,
      lineStops: 0,
      worstPriority: row.priority,
      oldestOpenAt: row.createdAt
    }
    s.openTickets += 1
    if (row.isLineStop) s.lineStops += 1
    if ((PRIORITY_RANK[row.priority] ?? 9) < (PRIORITY_RANK[s.worstPriority] ?? 9)) s.worstPriority = row.priority
    if ((time(row.createdAt) ?? 0) < (time(s.oldestOpenAt) ?? 0)) s.oldestOpenAt = row.createdAt
    stations.set(key, s)
  }
  const stationRows = [...stations.values()].sort((a, b) =>
    (b.lineStops - a.lineStops) || (b.openTickets - a.openTickets) ||
    ((PRIORITY_RANK[a.worstPriority] ?? 9) - (PRIORITY_RANK[b.worstPriority] ?? 9)) ||
    a.stationName.localeCompare(b.stationName))

  // Opened / resolved per calendar day of `timeZone` (the caller's organisation; UTC by default) over
  // the last TREND_DAYS days, today included. Days come from the calendar, not from multiples of 24 hours.
  const trend: DashboardTrendDay[] = lastDayKeys(now, TREND_DAYS, timeZone).map(date => ({ date, opened: 0, resolved: 0 }))
  const byDay = new Map(trend.map(d => [d.date, d]))
  const resolveMinutes: number[] = []
  const reactionMinutes: number[] = []
  for (const t of tickets) {
    const created = time(t.createdAt)
    if (created !== null) {
      const d = byDay.get(dayKeyIn(created, timeZone))
      if (d) d.opened += 1
    }
    const resolved = time(t.resolvedAt)
    if (resolved !== null && resolved <= now + 60_000) {
      const d = byDay.get(dayKeyIn(resolved, timeZone))
      if (!d) continue
      d.resolved += 1
      if (created !== null && resolved >= created) resolveMinutes.push((resolved - created) / 60_000)
      if (typeof t.reactionTimeMinutes === 'number' && t.reactionTimeMinutes >= 0) reactionMinutes.push(t.reactionTimeMinutes)
    }
  }
  const mean = (xs: number[]) => xs.length ? Math.round(xs.reduce((a, b) => a + b, 0) / xs.length * 10) / 10 : null

  return {
    counts: {
      open: open.length,
      lineStops: rows.filter(r => r.isLineStop).length,
      slaBreached: rows.filter(r => r.slaRemainingMs !== null && r.slaRemainingMs < 0).length,
      slaDueSoon: rows.filter(r => r.slaRemainingMs !== null && r.slaRemainingMs >= 0 && r.slaRemainingMs <= SLA_DUE_SOON_MS).length,
      unassigned: rows.filter(r => r.assignee === null).length,
      escalated: rows.filter(r => r.isEscalated).length,
      awaitingClose: tickets.filter(t => t.status === 'Resolved').length,
      assignedToMe: mine.length
    },
    attention: rows.slice(0, ATTENTION_LIMIT),
    mine: mine.slice(0, LIST_LIMIT),
    stations: stationRows.slice(0, LIST_LIMIT),
    trend,
    timeZone,
    meanTimeToResolveMinutes: mean(resolveMinutes),
    meanReactionMinutes: mean(reactionMinutes)
  }
}

/** Controllers (ClientPcs) by last report: offline ones longest-silent first. */
export function summarizeControllers(raw: Array<Record<string, unknown>>, now = Date.now()): DashboardControllerSummary {
  const controllers: DashboardController[] = raw.map(c => ({
    id: String(c.id ?? ''),
    name: String(c.displayName || c.hostname || c.name || c.id || ''),
    lastSeen: typeof c.lastSeen === 'string' ? c.lastSeen : (typeof c.lastOnline === 'string' ? c.lastOnline : null)
  })).filter(c => c.id)
  const isOnline = (c: DashboardController) => {
    const seen = time(c.lastSeen)
    return seen !== null && now - seen < CONTROLLER_OFFLINE_AFTER_MS
  }
  const offline = controllers.filter(c => !isOnline(c)).sort((a, b) => (time(a.lastSeen) ?? 0) - (time(b.lastSeen) ?? 0))
  return { total: controllers.length, online: controllers.length - offline.length, offline: offline.slice(0, LIST_LIMIT), offlineCount: offline.length }
}
