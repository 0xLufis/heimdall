import { describe, it, expect } from 'vitest'
import { DEFAULT_TIME_ZONE, dayKeyIn, lastDayKeys, normalizeTimeZone } from '~~/shared/timeZones'
import { summarizeTickets } from '~~/server/utils/dashboardSummary'
import type { MaintenanceTicket } from '~/types/maintenance'

/**
 * Owner decision 2026-11-16: time zones are per organisation, UTC by default. BFF side: validation and
 * the day buckets of the dashboard ticket trend (backend side: OrganizationTimeZoneTests.cs).
 */
describe('organisation time zone helpers', () => {
  it('accepts IANA names and UTC, refuses everything else', () => {
    expect(DEFAULT_TIME_ZONE).toBe('UTC')
    expect(normalizeTimeZone('utc')).toBe('UTC')
    expect(normalizeTimeZone(' Europe/Berlin ')).toBe('Europe/Berlin')
    expect(normalizeTimeZone('america/new_york')).toBe('America/New_York')
    for (const bad of [undefined, null, '', 42, 'Nowhere/City', 'W. Europe Standard Time', '+02:00', 'Europe/Berlin; x', 'x'.repeat(80)]) {
      expect(normalizeTimeZone(bad), String(bad)).toBeNull()
    }
  })

  it('puts an instant on the calendar day of the zone', () => {
    const lateEvening = Date.parse('2026-11-14T23:30:00Z')
    expect(dayKeyIn(lateEvening)).toBe('2026-11-14')
    expect(dayKeyIn(lateEvening, 'Europe/Berlin')).toBe('2026-11-15')
    expect(dayKeyIn(lateEvening, 'America/Chicago')).toBe('2026-11-14')
    expect(dayKeyIn(Date.parse('2026-11-14T03:00:00Z'), 'America/Chicago')).toBe('2026-11-13')
  })

  it('lists calendar days across a daylight-saving change without skipping or repeating one', () => {
    // Berlin: 25 October 2026 has 25 hours, 29 March 2026 has 23.
    expect(lastDayKeys(Date.parse('2026-10-26T09:00:00Z'), 4, 'Europe/Berlin')).toEqual(['2026-10-23', '2026-10-24', '2026-10-25', '2026-10-26'])
    expect(lastDayKeys(Date.parse('2026-03-30T09:00:00Z'), 3, 'Europe/Berlin')).toEqual(['2026-03-28', '2026-03-29', '2026-03-30'])
    // Half an hour after local midnight: already the new day in Berlin, still the old one in UTC.
    expect(lastDayKeys(Date.parse('2026-10-25T23:30:00Z'), 2, 'Europe/Berlin')).toEqual(['2026-10-25', '2026-10-26'])
    expect(lastDayKeys(Date.parse('2026-10-25T23:30:00Z'), 2)).toEqual(['2026-10-24', '2026-10-25'])
    expect(lastDayKeys(Date.parse('2026-03-01T12:00:00Z'), 3)).toEqual(['2026-02-27', '2026-02-28', '2026-03-01'])
  })
})

describe('dashboard ticket trend in the organisation time zone', () => {
  const ticket = (over: Partial<MaintenanceTicket>): MaintenanceTicket => ({
    id: Math.random().toString(36).slice(2), title: 't', status: 'Open', priority: 'Medium', createdAt: '2026-10-20T08:00:00Z', ...over
  } as MaintenanceTicket)
  const NOW = Date.parse('2026-10-26T09:00:00Z')
  const tickets = [
    // 22:30 UTC on Saturday the 24th is 00:30 on Sunday in Berlin (UTC+2 until 03:00 on the 25th).
    ticket({ createdAt: '2026-10-24T22:30:00Z' }),
    // Sunday has 25 hours there: 22:30 UTC is 23:30 local, still Sunday; 23:30 UTC is Monday.
    ticket({ createdAt: '2026-10-25T22:30:00Z', resolvedAt: '2026-10-25T23:30:00Z', status: 'Closed' })
  ]

  it('counts per local day and names the zone', () => {
    const s = summarizeTickets(tickets, {}, NOW, 'Europe/Berlin')
    expect(s.timeZone).toBe('Europe/Berlin')
    expect(s.trend).toHaveLength(7)
    expect(s.trend.slice(-3)).toEqual([
      { date: '2026-10-24', opened: 0, resolved: 0 },
      { date: '2026-10-25', opened: 2, resolved: 0 },
      { date: '2026-10-26', opened: 0, resolved: 1 }
    ])
    expect(s.meanTimeToResolveMinutes).toBe(60)
  })

  it('defaults to UTC days', () => {
    const s = summarizeTickets(tickets, {}, NOW)
    expect(s.timeZone).toBe('UTC')
    expect(s.trend.slice(-3)).toEqual([
      { date: '2026-10-24', opened: 1, resolved: 0 },
      { date: '2026-10-25', opened: 1, resolved: 1 },
      { date: '2026-10-26', opened: 0, resolved: 0 }
    ])
  })
})
