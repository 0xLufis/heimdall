import { describe, it, expect } from 'vitest'
import { absenceState, absenceOf, absenceEndOfDay, absenceStartOfDay, calendarDayOf, absenceCoversDay } from '../../../src/frontend/web/app/utils/absences'

const NOW = Date.parse('2026-11-26T09:00:00Z')

describe('absence state (ui-review A3)', () => {
  it('follows the backend rule: active, started and not yet ended', () => {
    expect(absenceState({ active: true, startDate: '2026-11-20T00:00:00Z', endDate: '2026-12-03T23:59:59+01:00' }, NOW)).toBe('current')
    // Otto's case: "until 2026-11-24" on 2026-11-26 is over.
    expect(absenceState({ active: true, startDate: '2026-11-17T00:00:00Z', endDate: '2026-11-24T00:00:00Z' }, NOW)).toBe('ended')
    expect(absenceState({ active: true, startDate: '2026-12-01T00:00:00Z', endDate: '2026-12-05T00:00:00Z' }, NOW)).toBe('upcoming')
    expect(absenceState({ active: false, startDate: '2026-11-20T00:00:00Z', endDate: '2026-12-05T00:00:00Z' }, NOW)).toBe('inactive')
    expect(absenceState({ active: true, endDate: null }, NOW)).toBe('ended')
  })

  it('picks the current absence of a person, else the upcoming, else the last ended one', () => {
    const rows = [
      { id: 'old', technicianId: 'u-otto', technicianName: 'Otto', active: true, startDate: '2026-11-17T00:00:00Z', endDate: '2026-11-24T00:00:00Z' },
      { id: 'next', technicianId: 'u-otto', technicianName: 'Otto', active: true, startDate: '2026-12-10T00:00:00Z', endDate: '2026-12-12T00:00:00Z' },
      { id: 'vera', technicianId: 'u-vera', technicianName: 'Vera', active: true, startDate: '2026-11-25T00:00:00Z', endDate: '2026-11-28T00:00:00Z' }
    ]
    expect(absenceOf(rows, { id: 'u-vera', name: 'Vera' }, NOW)?.id).toBe('vera')
    expect(absenceOf(rows, { id: 'u-otto', name: 'Otto' }, NOW)?.id).toBe('next')
    expect(absenceOf(rows.slice(0, 1), { id: 'u-otto', name: 'Otto' }, NOW)?.id).toBe('old')
    expect(absenceOf(rows, { id: 'u-nils', name: 'Nils' }, NOW)).toBeNull()
    // The id wins over a shared display name.
    expect(absenceOf(rows, { id: 'u-other', name: 'Vera' }, NOW)).toBeNull()
  })

  it('sends the end of the chosen last day in the viewer zone, and reads the day back', () => {
    // UTC instants (r10: the backend refuses any other offset with a 500), read back as the viewer's calendar day.
    expect(absenceEndOfDay('2026-12-03', 60)).toBe('2026-12-03T22:59:59Z')
    expect(absenceEndOfDay('2026-12-03', -300)).toBe('2026-12-04T04:59:59Z')
    expect(absenceEndOfDay('03.12.2026')).toBeNull()
    expect(calendarDayOf('2026-12-03T22:59:59Z', 60)).toBe('2026-12-03')
    expect(calendarDayOf('2026-12-04T04:59:59Z', -300)).toBe('2026-12-03')
    expect(calendarDayOf('2026-12-03')).toBe('2026-12-03')
    expect(calendarDayOf(absenceEndOfDay('2026-12-03'))).toBe('2026-12-03')
    expect(calendarDayOf(undefined)).toBe('')
  })

  it('starts a planned absence at the start of its first day, and today from now on', () => {
    expect(absenceStartOfDay('2026-12-07', new Date(NOW), 60)).toBe('2026-12-06T23:00:00Z')
    expect(absenceStartOfDay('2026-11-26', new Date(NOW), 60)).toBe(new Date(NOW).toISOString())
    expect(absenceStartOfDay('7.12.2026', new Date(NOW), 60)).toBeNull()
  })

  it('covers the calendar days from its start day to its last day', () => {
    const a = { active: true, startDate: '2026-11-25T08:00:00Z', endDate: absenceEndOfDay('2026-11-28')! }
    expect(absenceCoversDay(a, '2026-11-25')).toBe(true)
    expect(absenceCoversDay(a, '2026-11-28')).toBe(true)
    expect(absenceCoversDay(a, '2026-11-29')).toBe(false)
    expect(absenceCoversDay({ ...a, active: false }, '2026-11-26')).toBe(false)
  })
})
