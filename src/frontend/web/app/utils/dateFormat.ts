const MINUTE_MS = 60_000
const HOUR_MS = 60 * MINUTE_MS
const DAY_MS = 24 * HOUR_MS

/**
 * "just now", "5 min ago", "3 h ago", "2 d ago" for an ISO timestamp; "never" without one and
 * "unknown" when it does not parse. `now` lets a page pass its own ticking clock.
 */
export function relativeTimeLabel(iso: string | null | undefined, now: number = Date.now()): string {
  if (!iso) return 'never'
  const ms = now - Date.parse(iso)
  if (!Number.isFinite(ms)) return 'unknown'
  if (ms < MINUTE_MS) return 'just now'
  if (ms < HOUR_MS) return `${Math.floor(ms / MINUTE_MS)} min ago`
  if (ms < DAY_MS) return `${Math.floor(ms / HOUR_MS)} h ago`
  return `${Math.floor(ms / DAY_MS)} d ago`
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
