import { describe, it, expect } from 'vitest'
import { compareUrgency, isAssignedTo, summarizeControllers, summarizeTickets } from '~~/server/utils/dashboardSummary'
import { formatAgo, formatMinuteSpan, formatSpan, slaState } from '~/utils/dashboardFormat'
import type { MaintenanceTicket } from '~/types/maintenance'

const NOW = Date.parse('2026-11-15T12:00:00Z')
const iso = (offsetMinutes: number) => new Date(NOW + offsetMinutes * 60_000).toISOString()

let n = 0
function ticket(over: Partial<MaintenanceTicket>): MaintenanceTicket {
  n += 1
  return {
    id: `t-${n}`, ticketNumber: `TKT-${String(n).padStart(6, '0')}`, title: `Ticket ${n}`, status: 'Open', priority: 'Medium',
    createdAt: iso(-120), updatedAt: iso(-60), comments: [], attachments: [], assignedTechnicianId: '', assignedTechnicianName: 'Unassigned',
    ...over
  } as MaintenanceTicket
}

describe('operations dashboard summary', () => {
  it('counts what needs attention and ranks line stops, then breaches, then priority, then SLA', () => {
    const list = [
      ticket({ id: 'medium-due-soon', priority: 'Medium', slaDueAt: iso(30), assignedTechnicianId: 'Gary', assignedTechnicianName: 'Gary' }),
      ticket({ id: 'critical-ok', priority: 'Critical', slaDueAt: iso(600) }),
      ticket({ id: 'low-breached', priority: 'Low', slaDueAt: iso(-90), stationId: 'm-1', stationName: 'L01-OP010' }),
      ticket({ id: 'line-stop', priority: 'High', isLineStop: true, slaDueAt: iso(120), stationId: 'm-1', stationName: 'L01-OP010', isEscalated: true }),
      ticket({ id: 'placeholder-assignee', priority: 'High', assignedTechnicianId: 'Unassigned', stationId: 'm-2', stationName: 'L02-OP020' }),
      ticket({ id: 'resolved', status: 'Resolved', createdAt: iso(-300), resolvedAt: iso(-60), reactionTimeMinutes: 6 }),
      ticket({ id: 'closed', status: 'Closed', createdAt: iso(-200), resolvedAt: iso(-100), reactionTimeMinutes: 10 })
    ]
    const s = summarizeTickets(list, { id: 'u-1', name: 'Gary' }, NOW)

    expect(s.counts).toEqual({ open: 5, lineStops: 1, slaBreached: 1, slaDueSoon: 1, unassigned: 4, escalated: 1, awaitingClose: 1, assignedToMe: 1 })
    expect(s.attention.map(r => r.id)).toEqual(['line-stop', 'low-breached', 'critical-ok', 'placeholder-assignee', 'medium-due-soon'])
    expect(s.attention[1]!.slaRemainingMs).toBe(-90 * 60_000)
    expect(s.mine.map(r => r.id)).toEqual(['medium-due-soon'])
    // Stations: line stops first, then open count.
    expect(s.stations.map(x => [x.stationName, x.openTickets, x.lineStops, x.worstPriority])).toEqual([['L01-OP010', 2, 1, 'High'], ['L02-OP020', 1, 0, 'High']])
    // Mean of created -> resolved (240 and 100 minutes) and of the reaction times.
    expect(s.meanTimeToResolveMinutes).toBe(170)
    expect(s.meanReactionMinutes).toBe(8)
  })

  it('builds a 7-day opened / resolved series ending today (UTC)', () => {
    const s = summarizeTickets([
      ticket({ createdAt: iso(-10), status: 'Open' }),
      ticket({ createdAt: '2026-11-13T08:00:00Z', resolvedAt: '2026-11-14T08:00:00Z', status: 'Closed' }),
      ticket({ createdAt: '2026-11-01T08:00:00Z', status: 'Open' })
    ], {}, NOW)
    expect(s.trend.map(d => d.date)).toEqual(['2026-11-09', '2026-11-10', '2026-11-11', '2026-11-12', '2026-11-13', '2026-11-14', '2026-11-15'])
    expect(s.trend.find(d => d.date === '2026-11-13')).toMatchObject({ opened: 1, resolved: 0 })
    expect(s.trend.find(d => d.date === '2026-11-14')).toMatchObject({ opened: 0, resolved: 1 })
    expect(s.trend.find(d => d.date === '2026-11-15')).toMatchObject({ opened: 1, resolved: 0 })
    expect(s.meanTimeToResolveMinutes).toBe(1440)
    expect(s.meanReactionMinutes).toBeNull()
  })

  it('matches "assigned to me" by id or name, never the Unassigned placeholder', () => {
    expect(isAssignedTo(ticket({ assignedTechnicianId: 'u-1' }), { id: 'u-1' })).toBe(true)
    expect(isAssignedTo(ticket({ assignedTechnicianId: 'Gantry Gary', assignedTechnicianName: 'Gantry Gary' }), { id: 'u-9', name: 'gantry gary' })).toBe(true)
    expect(isAssignedTo(ticket({ assignedTechnicianId: 'Unassigned', assignedTechnicianName: 'Unassigned' }), { name: 'Unassigned' })).toBe(false)
  })

  it('urgency ties fall back to the oldest ticket', () => {
    const base = { ticketNumber: '', title: '', status: 'Open', priority: 'High', stationId: null, stationName: null, isLineStop: false, isEscalated: false, assignee: null, slaDueAt: null, slaRemainingMs: null }
    expect(compareUrgency({ ...base, id: 'a', createdAt: iso(-5) }, { ...base, id: 'b', createdAt: iso(-50) })).toBeGreaterThan(0)
  })

  it('controllers silent for 5 minutes or more are offline, longest silent first', () => {
    const s = summarizeControllers([
      { id: 'a', hostname: 'IPC-A', lastSeen: iso(-1) },
      { id: 'b', displayName: 'IPC-B', lastSeen: iso(-6) },
      { id: 'c', name: 'IPC-C', lastSeen: iso(-3000) },
      { id: 'd', name: 'IPC-D', lastSeen: null },
      { name: 'no id' }
    ], NOW)
    expect(s).toMatchObject({ total: 4, online: 1, offlineCount: 3 })
    expect(s.offline.map(c => c.name)).toEqual(['IPC-D', 'IPC-C', 'IPC-B'])
  })
})

describe('operations dashboard formatting', () => {
  it('formats spans, SLA state, last seen and minutes', () => {
    expect(formatSpan(30_000)).toBe('<1m')
    expect(formatSpan(45 * 60_000)).toBe('45m')
    expect(formatSpan(3 * 3600_000 + 12 * 60_000)).toBe('3h 12m')
    expect(formatSpan(2 * 86_400_000 + 3 * 3600_000)).toBe('2d 3h')
    expect(slaState(null)).toEqual({ label: 'No SLA', tone: 'none' })
    expect(slaState(-90 * 60_000)).toEqual({ label: '1h 30m overdue', tone: 'breached' })
    expect(slaState(20 * 60_000)).toEqual({ label: '20m left', tone: 'due-soon' })
    expect(slaState(5 * 3600_000)).toEqual({ label: '5h left', tone: 'ok' })
    expect(formatAgo(iso(-125), NOW)).toBe('2h 5m ago')
    expect(formatAgo(null, NOW)).toBe('never')
    expect(formatMinuteSpan(65.8)).toBe('1h 5m')
    expect(formatMinuteSpan(null)).toBe('—')
  })
})
