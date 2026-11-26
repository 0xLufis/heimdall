import { describe, it, expect } from 'vitest'
import { formatCalendarDate, formatDate, formatDateTime, formatTime, relativeTimeLabel } from '~/utils/dateFormat'

describe('relativeTimeLabel', () => {
  const now = Date.parse('2026-11-13T12:00:00Z')
  it('labels missing, unparseable and recent timestamps', () => {
    expect(relativeTimeLabel(null, now)).toBe('never')
    expect(relativeTimeLabel('not a date', now)).toBe('unknown')
    expect(relativeTimeLabel('2026-11-13T11:59:30Z', now)).toBe('just now')
  })
  it('uses minutes, hours and days', () => {
    expect(relativeTimeLabel('2026-11-13T11:55:00Z', now)).toBe('5 min ago')
    expect(relativeTimeLabel('2026-11-13T09:00:00Z', now)).toBe('3 h ago')
    expect(relativeTimeLabel('2026-11-11T12:00:00Z', now)).toBe('2 d ago')
  })
})

describe('absolute date forms', () => {
  // Local wall-clock values, so the expectations hold in every time zone the suite runs in.
  const local = new Date(2026, 10, 14, 8, 5, 9)
  it('formats date, date-time and time with a 24-hour clock', () => {
    expect(formatDateTime(local)).toBe('2026-11-14 08:05')
    expect(formatDateTime(local, true)).toBe('2026-11-14 08:05:09')
    expect(formatDate(local)).toBe('2026-11-14')
    expect(formatTime(local)).toBe('08:05')
    expect(formatTime(local, true)).toBe('08:05:09')
  })
  it('gives an em dash without a value or for an unparseable one', () => {
    for (const fn of [formatDateTime, formatDate, formatTime, formatCalendarDate]) {
      expect(fn(null)).toBe('—')
      expect(fn('')).toBe('—')
      expect(fn('not a date')).toBe('—')
    }
  })
  it('reads a calendar date from its own date part, whatever the time zone', () => {
    expect(formatCalendarDate('2026-11-28')).toBe('2026-11-28')
    expect(formatCalendarDate('2026-11-28T00:00:00Z')).toBe('2026-11-28')
    expect(formatCalendarDate(local)).toBe('2026-11-14')
  })
})
