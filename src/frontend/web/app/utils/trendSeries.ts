/**
 * How to read a `GET /api/analytics/trends` answer. `source: 'history'` means persisted per-minute
 * aggregates: points are minute averages (`resolutionSeconds: 60`), `bufferedSampleCount` /
 * `availableMetrics[].sampleCount` count minutes and `bufferCapacity` is the longest series.
 * `source: 'buffer'` (no history store) means the in-process sample buffer: raw samples, short windows.
 */

export type TrendSource = 'history' | 'buffer'

export interface TrendSeriesMeta {
  source?: TrendSource | string | null
  resolutionSeconds?: number | null
  bufferCapacity?: number
  bufferedSampleCount?: number
  bufferedFrom?: string | null
  bufferedTo?: string | null
  points?: unknown[]
}

export const BUFFER_RANGES = [
  { key: '5m', label: '5 min' },
  { key: '15m', label: '15 min' },
  { key: 'all', label: 'All buffered' }
] as const

export const HISTORY_RANGES = [
  { key: '1h', label: '1 h' },
  { key: '8h', label: '8 h' },
  { key: '24h', label: '24 h' },
  { key: '7d', label: '7 days' }
] as const

export type TrendRange = typeof BUFFER_RANGES[number]['key'] | typeof HISTORY_RANGES[number]['key']

export const isHistory = (d: TrendSeriesMeta | null | undefined) => d?.source === 'history'

export function trendRanges(d: TrendSeriesMeta | null | undefined): ReadonlyArray<{ key: TrendRange; label: string }> {
  return isHistory(d) ? HISTORY_RANGES : BUFFER_RANGES
}

/** A range of the other source mapped onto this one (switching source keeps a sensible window). */
export function rangeForSource(range: TrendRange, d: TrendSeriesMeta | null | undefined): TrendRange {
  const keys = trendRanges(d).map(r => r.key) as TrendRange[]
  if (keys.includes(range)) return range
  return isHistory(d) ? '8h' : 'all'
}

/** "minute averages" or "samples": what one point and one count are. */
export function trendUnitNoun(d: TrendSeriesMeta | null | undefined, plural = true): string {
  if (isHistory(d)) return plural ? 'minute averages' : 'minute average'
  return plural ? 'samples' : 'sample'
}

function time(iso?: string | null, withDate = false): string | null {
  const at = iso ? new Date(iso) : null
  if (!at || Number.isNaN(at.getTime())) return null
  return withDate ? at.toLocaleString() : at.toLocaleTimeString()
}

/** "12 of 480 minute averages shown · history covers …" or the buffered-sample wording; null without data. */
export function trendCoverageText(d: TrendSeriesMeta): string | null {
  if (!d.bufferedSampleCount) return null
  const from = time(d.bufferedFrom, isHistory(d))
  const to = time(d.bufferedTo, isHistory(d))
  const store = isHistory(d) ? 'history' : 'buffer'
  return `${d.points?.length ?? 0} of ${d.bufferedSampleCount} ${isHistory(d) ? 'minute averages' : 'buffered samples'} shown${from && to ? ` · ${store} covers ${from} – ${to}` : ''}`
}

/** The visualizer's one-line description of where the series comes from. */
export function trendSourceDescription(d: TrendSeriesMeta): string {
  if (isHistory(d)) {
    const days = d.bufferCapacity ? Math.round(d.bufferCapacity / 1440) : 0
    return `Per-minute averages from the stored telemetry history${d.resolutionSeconds ? ` (${d.resolutionSeconds} s resolution)` : ''}${days ? `, up to ${days} days` : ''}.`
  }
  return `The backend keeps the last ${d.bufferCapacity || 200} samples per metric in memory, so only a short, recent window exists.`
}
