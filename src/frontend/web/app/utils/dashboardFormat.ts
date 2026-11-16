/** Formatting of the operations dashboard (durations, SLA state, last-seen). */

/** `2d 3h`, `3h 12m`, `12m`, `<1m` for a non-negative span. */
export function formatSpan(ms: number): string {
  const minutes = Math.floor(Math.abs(ms) / 60_000)
  if (minutes < 1) return '<1m'
  const days = Math.floor(minutes / 1440)
  const hours = Math.floor((minutes % 1440) / 60)
  const mins = minutes % 60
  if (days > 0) return hours ? `${days}d ${hours}h` : `${days}d`
  if (hours > 0) return mins ? `${hours}h ${mins}m` : `${hours}h`
  return `${mins}m`
}

export type SlaTone = 'breached' | 'due-soon' | 'ok' | 'none'

/** The SLA cell: overdue (red), due within the hour (amber), time left, or no SLA. */
export function slaState(remainingMs: number | null, dueSoonMs = 60 * 60_000): { label: string; tone: SlaTone } {
  if (remainingMs === null) return { label: 'No SLA', tone: 'none' }
  if (remainingMs < 0) return { label: `${formatSpan(remainingMs)} overdue`, tone: 'breached' }
  return { label: `${formatSpan(remainingMs)} left`, tone: remainingMs <= dueSoonMs ? 'due-soon' : 'ok' }
}

/** `5m ago`, `3h ago`, `2d ago`, or `never`. */
export function formatAgo(iso: string | null | undefined, now = Date.now()): string {
  if (!iso) return 'never'
  const t = new Date(iso).getTime()
  if (!Number.isFinite(t)) return 'never'
  return `${formatSpan(now - t)} ago`
}

/** Minutes as `45m` / `1h 5m` / `2d 3h`; an em dash without a value. */
export function formatMinuteSpan(minutes: number | null | undefined): string {
  if (minutes === null || minutes === undefined || !Number.isFinite(minutes)) return '—'
  return minutes < 1 ? '<1m' : formatSpan(minutes * 60_000)
}
