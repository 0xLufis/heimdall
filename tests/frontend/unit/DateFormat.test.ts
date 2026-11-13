import { describe, it, expect } from 'vitest'
import { relativeTimeLabel } from '~/utils/dateFormat'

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
