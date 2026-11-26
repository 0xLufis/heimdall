import { formatValue } from './chartScale'

/**
 * How to read a `GET /api/v1/analytics/trends` answer. `source: 'history'` means persisted per-minute
 * aggregates: points are minute averages (`resolutionSeconds: 60`), `bufferedSampleCount` /
 * `availableMetrics[].sampleCount` count minutes and `bufferCapacity` is the longest series.
 * `source: 'buffer'` (no history store) means the in-process sample buffer: raw samples, short windows.
 *
 * `aggregation` says what one point is: `minute` (a minute average with its min / max), `bucket`
 * (mean, min and max of `resolutionSeconds` seconds: a long window was bucketed) or `raw`. The
 * regression, the outliers and the gaps are the server's (`statisticalTrends`, `outlierDetection`,
 * `gaps`): nothing here fits or filters the data again.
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
  /** `minute` | `bucket` | `raw`: what one point is. */
  aggregation?: string | null
  /** Measurements (minutes for history) the statistics were computed over, before bucketing. */
  measurementCount?: number | null
  /** Stored minutes left out because their value 0 means "no measurement" (a stopped station's cycle time). */
  excludedPointCount?: number | null
}

export const isBucketed = (d: TrendSeriesMeta | null | undefined) => d?.aggregation === 'bucket' && (d.resolutionSeconds ?? 0) > 60

/** "hourly", "5-minute", "6-hour", "daily": the size of one bucket as an adjective. */
export function bucketSizeWord(resolutionSeconds: number | null | undefined): string {
  const s = resolutionSeconds ?? 0
  if (s === 3600) return 'hourly'
  if (s === 86400) return 'daily'
  if (s > 0 && s % 86400 === 0) return `${s / 86400}-day`
  if (s > 0 && s % 3600 === 0) return `${s / 3600}-hour`
  if (s >= 60 && s % 60 === 0) return `${s / 60}-minute`
  return s > 0 ? `${s}-second` : ''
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

/** "hourly means", "minute averages" or "samples": what one point and one count are. */
export function trendUnitNoun(d: TrendSeriesMeta | null | undefined, plural = true): string {
  if (isBucketed(d)) return `${bucketSizeWord(d!.resolutionSeconds)} ${plural ? 'means' : 'mean'}`
  if (isHistory(d)) return plural ? 'minute averages' : 'minute average'
  return plural ? 'samples' : 'sample'
}

function time(iso?: string | null, withDate = false): string | null {
  const at = iso ? new Date(iso) : null
  if (!at || Number.isNaN(at.getTime())) return null
  return withDate
    ? at.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
    : at.toLocaleTimeString(undefined, { hourCycle: 'h23' })
}

/** "12 of 480 minute averages shown · history covers …" or the buffered-sample wording; null without data. */
export function trendCoverageText(d: TrendSeriesMeta): string | null {
  if (!d.bufferedSampleCount) return null
  const from = time(d.bufferedFrom, isHistory(d))
  const to = time(d.bufferedTo, isHistory(d))
  const store = isHistory(d) ? 'history' : 'buffer'
  const cover = from && to ? ` · ${store} covers ${from} – ${to}` : ''
  if (isBucketed(d)) {
    // A bucketed window: the points are means of many stored minutes; say both numbers.
    const minutes = d.measurementCount ?? 0
    return `${d.points?.length ?? 0} ${trendUnitNoun(d)} of ${minutes.toLocaleString('en-US')} measured ${minutes === 1 ? 'minute' : 'minutes'}${cover}`
  }
  return `${d.points?.length ?? 0} of ${d.bufferedSampleCount} ${isHistory(d) ? 'minute averages' : 'buffered samples'} shown${cover}`
}

/** The visualizer's one-line description of where the series comes from. */
export function trendSourceDescription(d: TrendSeriesMeta): string {
  if (isHistory(d)) {
    const days = d.bufferCapacity ? Math.round(d.bufferCapacity / 1440) : 0
    if (isBucketed(d)) {
      const word = bucketSizeWord(d.resolutionSeconds)
      return `${word.charAt(0).toUpperCase()}${word.slice(1)} means of the stored per-minute history, with each bucket's lowest and highest minute as a band${days ? `; up to ${days} days are kept` : ''}.`
    }
    return `Per-minute averages from the stored telemetry history${d.resolutionSeconds ? ` (${d.resolutionSeconds} s resolution)` : ''}${days ? `, up to ${days} days` : ''}.`
  }
  return `The backend keeps the last ${d.bufferCapacity || 200} samples per metric in memory, so only a short, recent window exists.`
}

// ───────────────────────────────────────────────────────────────── chart inputs

export interface TrendChartPoint {
  /** Epoch milliseconds. */
  t: number
  value: number
  flagged: boolean
  note?: string
  /** Lowest / highest value inside the minute or bucket; absent for raw samples. */
  min?: number
  max?: number
  /** Measurements (minutes) inside a bucket. */
  count?: number
}

export interface TrendPointInput {
  timestamp: string
  value: number
  isAnomaly?: boolean
  zScore?: number
  min?: number | null
  max?: number | null
  count?: number | null
}

const finite = (v: unknown): v is number => typeof v === 'number' && Number.isFinite(v)

/**
 * Trend points placed in time: rows without a readable timestamp or value are dropped, the rest
 * is sorted, so the chart can use real time on its x axis. Values are taken as the server sent
 * them: it already leaves out the minutes whose 0 means "no measurement" and lists them as gaps.
 */
export function toChartPoints(points: ReadonlyArray<TrendPointInput>): TrendChartPoint[] {
  const out: TrendChartPoint[] = []
  for (const p of points) {
    const t = Date.parse(p.timestamp)
    if (!Number.isFinite(t) || !finite(p.value)) continue
    const flagged = p.isAnomaly === true
    out.push({
      t,
      value: p.value,
      flagged,
      note: flagged && finite(p.zScore) ? `${formatValue(Math.abs(p.zScore))} robust σ ${p.zScore < 0 ? 'below' : 'above'} the rolling median` : undefined,
      ...(finite(p.min) && finite(p.max) ? { min: p.min, max: p.max } : {}),
      ...(finite(p.count) ? { count: p.count } : {})
    })
  }
  return out.sort((a, b) => a.t - b.t)
}

// ───────────────────────────────────────────────────────────────── gaps

export type TrendGapReason = 'stopped' | 'noData'

export interface TrendGapInput { from: string; to: string; minutes?: number; reason?: string }

export interface TrendChartGap {
  /** Epoch milliseconds: first instant without a measurement, and the first with one again. */
  from: number
  to: number
  minutes: number
  /** `stopped`: the station reported 0 where 0 means no measurement; `noData`: nothing was stored. */
  reason: TrendGapReason
}

/** The server's `gaps[]` placed in time, oldest first; unreadable rows are dropped. */
export function toChartGaps(gaps: ReadonlyArray<TrendGapInput> | null | undefined): TrendChartGap[] {
  const out: TrendChartGap[] = []
  for (const g of gaps ?? []) {
    const from = Date.parse(g.from)
    const to = Date.parse(g.to)
    if (!Number.isFinite(from) || !Number.isFinite(to) || to <= from) continue
    out.push({ from, to, minutes: finite(g.minutes) ? g.minutes : (to - from) / 60_000, reason: g.reason === 'stopped' ? 'stopped' : 'noData' })
  }
  return out.sort((a, b) => a.from - b.from)
}

/** "3 stops (1 h 12 min) · 1 stretch without data (40 min)"; null without gaps. `gapCount` is the server's total. */
export function describeGaps(gaps: readonly TrendChartGap[], gapCount?: number | null): string | null {
  if (!gaps.length) return null
  const span = (minutes: number) => {
    const m = Math.round(minutes)
    return m >= 60 ? `${Math.floor(m / 60)} h${m % 60 ? ` ${m % 60} min` : ''}` : `${m} min`
  }
  const part = (reason: TrendGapReason, one: string, many: string) => {
    const list = gaps.filter(g => g.reason === reason)
    if (!list.length) return ''
    return `${list.length} ${list.length === 1 ? one : many} (${span(list.reduce((sum, g) => sum + g.minutes, 0))})`
  }
  const text = [part('stopped', 'stop', 'stops'), part('noData', 'stretch without data', 'stretches without data')].filter(Boolean).join(' · ')
  return gapCount && gapCount > gaps.length ? `${text} · ${gaps.length} of ${gapCount} gaps listed` : text
}

// ───────────────────────────────────────────────────────────────── regression (the server's)

/** The regression fields of the backend's `RollingTrendsDto` this module reads. */
export interface TrendRegression {
  /** Change of the value per hour, least squares against time. */
  slopePerHour?: number | null
  /** Unit of the slope, e.g. `s/h`. */
  slopeUnit?: string | null
  /** The fitted value at `interceptAt` (the first measurement). */
  linearRegressionIntercept?: number | null
  interceptAt?: string | null
  /** Hours from the first to the last measurement. */
  windowHours?: number | null
  /** Change of the fitted line over the window. */
  changeOverWindow?: number | null
  r2Score?: number | null
}

export interface TrendFit {
  fromT: number
  fromValue: number
  toT: number
  toValue: number
  /** Change of the value per hour. */
  slopePerHour: number
  /** Change of the fitted line from the first to the last measurement. */
  changeOverWindow: number
  r2: number
}

/**
 * The server's regression as a line to draw: from `interceptAt` (value `linearRegressionIntercept`)
 * over `windowHours`, ending `changeOverWindow` higher. Null when the server sent no fit against
 * time (an older backend, or no points): the client does not fit the data itself.
 */
export function serverFit(stats: TrendRegression | null | undefined): TrendFit | null {
  if (!stats || !finite(stats.slopePerHour) || !finite(stats.linearRegressionIntercept) || !stats.interceptAt) return null
  const fromT = Date.parse(stats.interceptAt)
  const hours = finite(stats.windowHours) ? stats.windowHours : 0
  if (!Number.isFinite(fromT) || hours <= 0) return null
  const change = finite(stats.changeOverWindow) ? stats.changeOverWindow : stats.slopePerHour * hours
  return {
    fromT,
    fromValue: stats.linearRegressionIntercept,
    toT: fromT + hours * 3_600_000,
    toValue: stats.linearRegressionIntercept + change,
    slopePerHour: stats.slopePerHour,
    changeOverWindow: change,
    r2: finite(stats.r2Score) ? stats.r2Score : 0
  }
}

/** "Linear fit: +0.12 s per hour · +0.96 s over the window · R² 0.41" (per minute for windows under an hour). */
export function describeFit(fit: TrendFit, unit: string): string {
  const spanHours = (fit.toT - fit.fromT) / 3_600_000
  const perMinute = spanHours < 1
  const slope = perMinute ? fit.slopePerHour / 60 : fit.slopePerHour
  const signed = (v: number) => `${v > 0 ? '+' : ''}${formatValue(v)}${unit ? ` ${unit}` : ''}`
  return `Linear fit: ${signed(slope)} per ${perMinute ? 'minute' : 'hour'} · ${signed(fit.changeOverWindow)} over the window · R² ${fit.r2.toFixed(2)}`
}

// ───────────────────────────────────────────────────────────────── outliers (the server's method)

/** The backend's `OutlierDetectionDto`. */
export interface OutlierDetection {
  method?: string | null
  halfWindowPoints?: number | null
  maxNeighbourMinutes?: number | null
  warningThreshold?: number | null
  criticalThreshold?: number | null
}

/** Short legend label: "Outlier (rolling median, > 3.5 robust σ)". */
export function outlierLegend(method: OutlierDetection | null | undefined): string {
  if (!method || method.method !== 'hampel') return 'Outlier'
  return `Outlier (rolling median, > ${formatValue(method.warningThreshold ?? 3.5)} robust σ)`
}

/**
 * One sentence on how outliers were found, from the server's `outlierDetection`: each measurement
 * against the median of its neighbours, in robust standard deviations.
 */
export function describeOutlierMethod(method: OutlierDetection | null | undefined): string {
  if (!method || method.method !== 'hampel') return 'Outliers are flagged by the server.'
  const neighbours = method.halfWindowPoints ?? 30
  const within = finite(method.maxNeighbourMinutes) && method.maxNeighbourMinutes > 0
    ? ` (not further than ${formatValue(method.maxNeighbourMinutes)} min away)` : ''
  const critical = finite(method.criticalThreshold) ? `; above ${formatValue(method.criticalThreshold)} it is critical` : ''
  return `Each measurement is compared with the median of its ${neighbours} neighbours on each side${within} and flagged when it lies more than ` +
    `${formatValue(method.warningThreshold ?? 3.5)} robust standard deviations (1.4826 × MAD) away${critical}. A change of level moves the median with it and flags nothing.`
}
