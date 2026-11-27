/** Formatting of the operations dashboard (durations, SLA state, last-seen), in the current language (`dashboard.span.*`). */

import { currentAppLocale, translate, type MessageKey } from '~/composables/useAppI18n'

const tr = (key: MessageKey, params?: Record<string, string | number>) => translate(currentAppLocale(), key, params)

/** `2d 3h`, `3h 12m`, `12m`, `<1m` for a non-negative span. */
export function formatSpan(ms: number): string {
  const minutes = Math.floor(Math.abs(ms) / 60_000)
  if (minutes < 1) return tr('dashboard.span.lessThanMinute')
  const days = Math.floor(minutes / 1440)
  const hours = Math.floor((minutes % 1440) / 60)
  const mins = minutes % 60
  if (days > 0) return hours ? tr('dashboard.span.daysHours', { d: days, h: hours }) : tr('dashboard.span.days', { d: days })
  if (hours > 0) return mins ? tr('dashboard.span.hoursMinutes', { h: hours, m: mins }) : tr('dashboard.span.hours', { h: hours })
  return tr('dashboard.span.minutes', { m: mins })
}

export type SlaTone = 'breached' | 'due-soon' | 'ok' | 'none'

/** The SLA cell: overdue (red), due within the hour (amber), time left, or no SLA. */
export function slaState(remainingMs: number | null, dueSoonMs = 60 * 60_000): { label: string; tone: SlaTone } {
  if (remainingMs === null) return { label: tr('dashboard.span.slaNone'), tone: 'none' }
  if (remainingMs < 0) return { label: tr('dashboard.span.slaOverdue', { span: formatSpan(remainingMs) }), tone: 'breached' }
  return { label: tr('dashboard.span.slaLeft', { span: formatSpan(remainingMs) }), tone: remainingMs <= dueSoonMs ? 'due-soon' : 'ok' }
}

/** `5m ago`, `3h ago`, `2d ago`, or `never`. */
export function formatAgo(iso: string | null | undefined, now = Date.now()): string {
  if (!iso) return tr('common.time.never')
  const t = new Date(iso).getTime()
  if (!Number.isFinite(t)) return tr('common.time.never')
  return tr('dashboard.span.ago', { span: formatSpan(now - t) })
}

/** Minutes as `45m` / `1h 5m` / `2d 3h`; an em dash without a value. */
export function formatMinuteSpan(minutes: number | null | undefined): string {
  if (minutes === null || minutes === undefined || !Number.isFinite(minutes)) return '—'
  return minutes < 1 ? tr('dashboard.span.lessThanMinute') : formatSpan(minutes * 60_000)
}
