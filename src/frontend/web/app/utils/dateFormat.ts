import { currentAppLocale, translate } from '~/composables/useAppI18n'

const MINUTE_MS = 60_000
const HOUR_MS = 60 * MINUTE_MS
const DAY_MS = 24 * HOUR_MS

/**
 * "just now", "5 min ago", "3 h ago", "2 d ago" for an ISO timestamp; "never" without one and
 * "unknown" when it does not parse. `now` lets a page pass its own ticking clock. In the app's current
 * language ("most", "5 perce", "3 órája", "2 napja" in Hungarian; `common.time` messages).
 */
export function relativeTimeLabel(iso: string | null | undefined, now: number = Date.now()): string {
  const locale = currentAppLocale()
  if (!iso) return translate(locale, 'common.time.never')
  const ms = now - Date.parse(iso)
  if (!Number.isFinite(ms)) return translate(locale, 'common.time.unknown')
  if (ms < MINUTE_MS) return translate(locale, 'common.time.justNow')
  if (ms < HOUR_MS) return translate(locale, 'common.time.minutesAgo', { count: Math.floor(ms / MINUTE_MS) })
  if (ms < DAY_MS) return translate(locale, 'common.time.hoursAgo', { count: Math.floor(ms / HOUR_MS) })
  return translate(locale, 'common.time.daysAgo', { count: Math.floor(ms / DAY_MS) })
}

const pad = (n: number) => String(n).padStart(2, '0')

/**
 * `2026-11-14 20:30` in the viewer's time zone (sortable, no locale ambiguity); an em dash without
 * a value or when it does not parse. `seconds` adds `:ss`.
 */
export function formatDateTime(value: string | number | Date | null | undefined, seconds = false): string {
  if (value === null || value === undefined || value === '') return '—'
  const d = value instanceof Date ? value : new Date(value)
  if (!Number.isFinite(d.getTime())) return '—'
  const base = `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`
  return seconds ? `${base}:${pad(d.getSeconds())}` : base
}

/** `2026-11-14`; an em dash without a value. */
export function formatDate(value: string | number | Date | null | undefined): string {
  const text = formatDateTime(value)
  return text === '—' ? text : text.slice(0, 10)
}

/** `20:30` (24-hour clock, viewer's time zone); `seconds` adds `:ss`. An em dash without a value. */
export function formatTime(value: string | number | Date | null | undefined, seconds = false): string {
  const text = formatDateTime(value, seconds)
  return text === '—' ? text : text.slice(11)
}

/**
 * A day with its weekday, for day headings and day buckets: `Thu 2026-11-26` (the ISO date of the app with a short
 * weekday in the app's language, `Cs 2026-11-26` in Hungarian; never "Thursday, November 26" or "Fri, Nov 20"). A
 * `YYYY-MM-DD` string is taken as that calendar day; any other value as the viewer's local day. An em dash without a
 * value.
 */
export function formatDayLabel(value: string | number | Date | null | undefined): string {
  const date = formatCalendarDate(value)
  if (date === '—') return date
  const [y, m, d] = date.split('-').map(Number)
  const weekday = translate(currentAppLocale(), `common.time.weekday.${new Date(Date.UTC(y!, m! - 1, d!)).getUTCDay()}`)
  return `${weekday} ${date}`
}

const CALENDAR_DATE = /^(\d{4}-\d{2}-\d{2})(?:$|T)/

/**
 * A calendar date without a time of day (an absence's last day, a roster day): `2026-11-14` taken from
 * the value's own date part, so `2026-11-14` and `2026-11-14T00:00:00Z` read the same in every time
 * zone instead of shifting to the 13th west of UTC. Any other value goes through {@link formatDate}.
 */
export function formatCalendarDate(value: string | number | Date | null | undefined): string {
  if (typeof value === 'string') {
    const match = CALENDAR_DATE.exec(value.trim())
    if (match) return match[1]!
  }
  return formatDate(value)
}
