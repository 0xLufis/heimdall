import { describe, it, expect } from 'vitest'
import { formatCalendarDate, formatDate, formatDateTime, formatDayLabel, formatTime, relativeTimeLabel } from '~/utils/dateFormat'
import { useAppI18n } from '~/composables/useAppI18n'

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

describe('date words follow the app language', () => {
  it('Hungarian relative times and weekdays; the date itself keeps the one ISO format', () => {
    const { setLocale } = useAppI18n()
    const now = Date.parse('2026-11-13T12:00:00Z')
    setLocale('hu')
    try {
      expect(relativeTimeLabel(null, now)).toBe('soha')
      expect(relativeTimeLabel('2026-11-13T11:59:30Z', now)).toBe('most')
      expect(relativeTimeLabel('2026-11-13T11:55:00Z', now)).toBe('5 perce')
      expect(relativeTimeLabel('2026-11-13T09:00:00Z', now)).toBe('3 órája')
      expect(relativeTimeLabel('2026-11-11T12:00:00Z', now)).toBe('2 napja')
      expect(formatDayLabel('2026-11-26')).toBe('Cs 2026-11-26')
    } finally {
      setLocale('en')
    }
    expect(formatDayLabel('2026-11-26')).toBe('Thu 2026-11-26')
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

describe('dates on screen go through utils/dateFormat.ts', () => {
  // Pages and components format instants with formatDate / formatDateTime / formatTime (one date order, 24-hour
  // clock). Exceptions, each a label that is not an instant's date: chart axes and tooltips (compact "Nov 20, 14:00"
  // ticks) and the shop-floor terminal's wall clock. Day headings (ticket trend, escalation heat map, the Operations
  // greeting) use formatDayLabel (UI review r10).
  const ALLOWED = new Set([
    'components/charts/TimeSeriesChart.vue',
    'components/analytics/TelemetryTrendVisualizer.vue',
    'pages/terminal/machine/[id].vue'
  ])
  it('no page or component calls toLocaleDateString / toLocaleTimeString or a date\'s toLocaleString', async () => {
    const fs = await import('node:fs')
    const path = await import('node:path')
    const root = path.resolve(__dirname, '../../../src/frontend/web/app')
    const offenders: string[] = []
    const walk = (dir: string) => {
      for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, entry.name)
        if (entry.isDirectory()) walk(full)
        else if (entry.name.endsWith('.vue')) {
          const rel = path.relative(root, full).split(path.sep).join('/')
          if (!rel.startsWith('pages/') && !rel.startsWith('components/')) continue
          if (ALLOWED.has(rel)) continue
          const text = fs.readFileSync(full, 'utf-8')
          if (/\.toLocale(Date|Time)String\(|new Date\([^)]*\)\.toLocaleString\(/.test(text)) offenders.push(rel)
        }
      }
    }
    walk(root)
    expect(offenders).toEqual([])
  })
})
