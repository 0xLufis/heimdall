/**
 * Shared, pure chart maths for the hand-built SVG / canvas charts (no chart library is installed):
 * round axis ticks, y-domains, a real time axis, gap handling, decimation, nearest-point lookup,
 * a least-squares fit and number formatting. Nothing here produces data: every function only
 * places or labels values it is given.
 */

// ─────────────────────────────────────────────────────────────────── numeric axis

/** The 1 / 2 / 5 × 10^n step closest to `span / target` from above. */
export function niceStep(span: number, target = 4): number {
  if (!Number.isFinite(span) || span <= 0) return 1
  const raw = span / Math.max(1, target)
  const power = 10 ** Math.floor(Math.log10(raw))
  const unit = raw / power
  const nice = unit <= 1 ? 1 : unit <= 2 ? 2 : unit <= 5 ? 5 : 10
  return nice * power
}

/** Decimals needed to print multiples of `step` without rounding them into each other. */
export function stepDecimals(step: number): number {
  if (!Number.isFinite(step) || step <= 0) return 0
  return Math.min(6, Math.max(0, -Math.floor(Math.log10(step) + 1e-9)))
}

const snap = (value: number, step: number) => {
  const decimals = stepDecimals(step) + 2
  return Number(value.toFixed(decimals))
}

export interface AxisScale {
  /** Axis ends: multiples of `step` that enclose the data. */
  min: number
  max: number
  step: number
  ticks: number[]
}

/** Round ticks enclosing [min, max]; a flat or empty range is opened so it never divides by zero. */
export function niceScale(min: number, max: number, target = 4): AxisScale {
  let lo = Number.isFinite(min) ? min : 0
  let hi = Number.isFinite(max) ? max : lo + 1
  if (hi < lo) [lo, hi] = [hi, lo]
  if (hi === lo) {
    const pad = Math.abs(lo) > 0 ? Math.abs(lo) * 0.05 : 1
    lo -= pad
    hi += pad
  }
  const step = niceStep(hi - lo, target)
  const axisMin = snap(Math.floor(lo / step + 1e-9) * step, step)
  const axisMax = snap(Math.ceil(hi / step - 1e-9) * step, step)
  const ticks: number[] = []
  for (let v = axisMin; v <= axisMax + step / 2; v = snap(v + step, step)) ticks.push(v)
  return { min: axisMin, max: axisMax, step, ticks }
}

export interface LineDomainOptions {
  /** Share of the data range added above and below (default 8 %). */
  pad?: number
  /** Hard bounds the padding must not cross (e.g. 0 and 100 for a percentage). */
  floor?: number | null
  ceiling?: number | null
  target?: number
}

/**
 * Y axis of a line chart: the data range plus a little air, on round ticks. Lines need no zero
 * baseline, but the padding never invents impossible values: data that is never negative keeps an
 * axis that is never negative, and `floor` / `ceiling` bound it explicitly.
 */
export function lineScale(values: readonly number[], options: LineDomainOptions = {}): AxisScale {
  let lo = Infinity
  let hi = -Infinity
  for (const v of values) {
    if (!Number.isFinite(v)) continue
    if (v < lo) lo = v
    if (v > hi) hi = v
  }
  if (lo === Infinity) return niceScale(0, 1, options.target)
  const pad = (hi - lo) * (options.pad ?? 0.08)
  const floor = options.floor ?? (lo >= 0 ? 0 : null)
  const ceiling = options.ceiling ?? null
  let paddedLo = lo - pad
  let paddedHi = hi + pad
  if (floor !== null && lo >= floor) paddedLo = Math.max(floor, paddedLo)
  if (ceiling !== null && hi <= ceiling) paddedHi = Math.min(ceiling, paddedHi)
  const scale = niceScale(paddedLo, paddedHi, options.target)
  // Rounding outwards must not cross the bounds either.
  if (floor !== null && lo >= floor && scale.min < floor) scale.min = floor
  if (ceiling !== null && hi <= ceiling && scale.max > ceiling) scale.max = ceiling
  scale.ticks = scale.ticks.filter(t => t >= scale.min - 1e-9 && t <= scale.max + 1e-9)
  return scale
}

/**
 * How many y ticks a plot of this height can carry without their labels touching: one per
 * `minGap` pixels (default 28: an 11 px label plus air), at least 2, at most `max` (default 6).
 * An 80 px chart gets 2 to 3 ticks, a 300 px chart 6.
 */
export function tickCountForHeight(plotHeight: number, minGap = 28, max = 6): number {
  if (!Number.isFinite(plotHeight) || plotHeight <= 0) return 2
  return Math.max(2, Math.min(max, Math.floor(plotHeight / minGap)))
}

/**
 * The scale with at most `maxTicks` ticks: when rounding outwards produced more, every n-th tick is
 * kept, counted from the lowest, so the kept ticks stay evenly spaced round values. `step` follows
 * (labels keep the decimals the kept ticks need); `min` / `max` are unchanged.
 */
export function limitTicks(scale: AxisScale, maxTicks: number): AxisScale {
  const limit = Math.max(2, Math.floor(maxTicks))
  if (scale.ticks.length <= limit) return scale
  const every = Math.ceil((scale.ticks.length - 1) / (limit - 1))
  const ticks = scale.ticks.filter((_, i) => i % every === 0)
  return { ...scale, ticks, step: snap(scale.step * every, scale.step) }
}

/** Y axis of a bar chart of counts: starts at zero, whole-number ticks, never a repeated label. */
export function countScale(max: number, target = 3): AxisScale {
  const top = Math.max(1, Math.ceil(Number.isFinite(max) ? max : 0))
  const step = Math.max(1, niceStep(top, target))
  const axisMax = Math.ceil(top / step) * step
  const ticks: number[] = []
  for (let v = 0; v <= axisMax; v += step) ticks.push(v)
  return { min: 0, max: axisMax, step, ticks }
}

/**
 * Y range of a sparkline, which has no axis to show how small its swings are: the data range, but
 * never narrower than `minRelativeSpan` of the level (default 2 %). Noise of a few hundredths of a
 * percent then stays a nearly flat line instead of filling the height like a real excursion.
 */
export function sparklineDomain(min: number, max: number, minRelativeSpan = 0.02): [number, number] {
  if (!Number.isFinite(min) || !Number.isFinite(max)) return [0, 1]
  const mid = (min + max) / 2
  const least = Math.abs(mid) * minRelativeSpan || 1
  const span = Math.max(max - min, least)
  return [mid - span / 2, mid + span / 2]
}

/** Maps a value of [d0, d1] onto [r0, r1]; a collapsed domain lands mid-range. */
export function scaleLinear(d0: number, d1: number, r0: number, r1: number): (value: number) => number {
  const span = d1 - d0
  if (span === 0) return () => (r0 + r1) / 2
  return value => r0 + ((value - d0) / span) * (r1 - r0)
}

// ─────────────────────────────────────────────────────────────────── number text

/** Axis label of a tick: one style per axis, compact (10K) once the axis reaches 10 000. */
export function formatTick(value: number, scale: Pick<AxisScale, 'step' | 'max' | 'min'>): string {
  const reach = Math.max(Math.abs(scale.max), Math.abs(scale.min))
  if (reach >= 10_000) {
    return new Intl.NumberFormat('en-US', { notation: 'compact', maximumFractionDigits: scale.step >= 1000 ? (scale.step % 1000 === 0 ? 0 : 1) : 2 }).format(value)
  }
  const decimals = stepDecimals(scale.step)
  return value.toLocaleString('en-US', { minimumFractionDigits: decimals, maximumFractionDigits: decimals })
}

/** A measured value for tiles and tooltips: about four significant digits, grouped thousands. */
export function formatValue(value: number | null | undefined): string {
  if (typeof value !== 'number' || !Number.isFinite(value)) return '—'
  const abs = Math.abs(value)
  const decimals = abs >= 1000 ? 0 : abs >= 100 ? 1 : abs >= 10 ? 2 : 3
  return value.toLocaleString('en-US', { maximumFractionDigits: decimals })
}

// ─────────────────────────────────────────────────────────────────── time axis

const MINUTE = 60_000
const HOUR = 60 * MINUTE
const DAY = 24 * HOUR
const TIME_STEPS = [
  1000, 5000, 15_000, 30_000,
  MINUTE, 2 * MINUTE, 5 * MINUTE, 10 * MINUTE, 15 * MINUTE, 30 * MINUTE,
  HOUR, 2 * HOUR, 3 * HOUR, 6 * HOUR, 12 * HOUR,
  DAY, 2 * DAY, 7 * DAY
]

export interface TimeAxis {
  step: number
  ticks: number[]
}

/**
 * Ticks on round local clock times inside [from, to]. `offsetMinutes` is the viewer's UTC offset
 * (minutes east of UTC); day and hour steps are aligned to local midnight, not to UTC.
 */
export function timeTicks(from: number, to: number, target = 6, offsetMinutes = -new Date(to).getTimezoneOffset()): TimeAxis {
  if (!(to > from)) return { step: MINUTE, ticks: [] }
  const raw = (to - from) / Math.max(1, target)
  const step = TIME_STEPS.find(s => s >= raw) ?? TIME_STEPS[TIME_STEPS.length - 1]!
  const shift = offsetMinutes * MINUTE
  const ticks: number[] = []
  for (let t = Math.ceil((from + shift) / step) * step - shift; t <= to; t += step) ticks.push(t)
  return { step, ticks }
}

/** "14:05", "14:05:30" below a minute, "Nov 14" for day steps. */
export function formatTimeTick(t: number, step: number, locale?: string, timeZone?: string): string {
  const at = new Date(t)
  if (step >= DAY) return at.toLocaleDateString(locale, { month: 'short', day: 'numeric', timeZone })
  return at.toLocaleTimeString(locale, { hour: '2-digit', minute: '2-digit', second: step < MINUTE ? '2-digit' : undefined, hourCycle: 'h23', timeZone })
}

/** Tick labels for a whole axis: a clock time, with the date added where the day changes. */
export function timeTickLabels(axis: TimeAxis, locale?: string, timeZone?: string): Array<{ t: number; label: string; date: string | null }> {
  let previousDay = ''
  return axis.ticks.map((t, i) => {
    const day = new Date(t).toLocaleDateString(locale, { month: 'short', day: 'numeric', timeZone })
    const showDate = axis.step < DAY && (i === 0 || day !== previousDay)
    previousDay = day
    return { t, label: formatTimeTick(t, axis.step, locale, timeZone), date: showDate ? day : null }
  })
}

/** "UTC+1", "UTC-5:30", "UTC": the zone every time on a chart is printed in. */
export function utcOffsetLabel(offsetMinutes = -new Date().getTimezoneOffset()): string {
  if (!offsetMinutes) return 'UTC'
  const sign = offsetMinutes > 0 ? '+' : '-'
  const abs = Math.abs(offsetMinutes)
  const minutes = abs % 60
  return `UTC${sign}${Math.floor(abs / 60)}${minutes ? `:${String(minutes).padStart(2, '0')}` : ''}`
}

/** A span of time in words: "45 s", "12 min", "8 h", "2.8 d". */
export function formatTimeSpan(ms: number): string {
  if (!Number.isFinite(ms) || ms < 0) return '—'
  if (ms < 90_000) return `${Math.round(ms / 1000)} s`
  if (ms < 90 * MINUTE) return `${Math.round(ms / MINUTE)} min`
  if (ms < 36 * HOUR) return `${Math.round((ms / HOUR) * 10) / 10} h`
  return `${Math.round((ms / DAY) * 10) / 10} d`
}

// ─────────────────────────────────────────────────────────────────── series shape

/** Median distance between consecutive times; null with fewer than two. */
export function medianInterval(times: readonly number[]): number | null {
  if (times.length < 2) return null
  const gaps: number[] = []
  for (let i = 1; i < times.length; i++) gaps.push(times[i]! - times[i - 1]!)
  gaps.sort((a, b) => a - b)
  return gaps[Math.floor(gaps.length / 2)]!
}

/**
 * Index ranges [start, end] of runs without a hole. Two neighbours further apart than `maxGap`
 * belong to different runs, so a line is not drawn across time in which nothing was measured.
 */
export function splitAtGaps(times: readonly number[], maxGap: number): Array<[number, number]> {
  const runs: Array<[number, number]> = []
  if (times.length === 0) return runs
  let start = 0
  for (let i = 1; i < times.length; i++) {
    if (times[i]! - times[i - 1]! > maxGap) {
      runs.push([start, i - 1])
      start = i
    }
  }
  runs.push([start, times.length - 1])
  return runs
}

/**
 * Indices to draw for a run that has more points than pixels: per pixel column the first, lowest,
 * highest and last point, so peaks and dips survive. Returns every index when the run is short.
 */
export function decimateMinMax(times: readonly number[], values: readonly number[], start: number, end: number, columns: number): number[] {
  const count = end - start + 1
  if (count <= columns * 4 || columns < 1) {
    const all: number[] = []
    for (let i = start; i <= end; i++) all.push(i)
    return all
  }
  const t0 = times[start]!
  const span = times[end]! - t0 || 1
  const picked: number[] = []
  let column = -1
  let first = start
  let lo = start
  let hi = start
  let last = start
  const flush = () => {
    const set = [first, Math.min(lo, hi), Math.max(lo, hi), last]
    for (const i of set) if (picked[picked.length - 1] !== i && !picked.includes(i, picked.length - 4)) picked.push(i)
  }
  for (let i = start; i <= end; i++) {
    const c = Math.min(columns - 1, Math.floor(((times[i]! - t0) / span) * columns))
    if (c !== column) {
      if (column !== -1) flush()
      column = c
      first = lo = hi = i
    }
    if (values[i]! < values[lo]!) lo = i
    if (values[i]! > values[hi]!) hi = i
    last = i
  }
  flush()
  return picked.sort((a, b) => a - b)
}

/** Index of the time closest to `t` in an ascending list; -1 when the list is empty. */
export function nearestIndex(times: readonly number[], t: number): number {
  if (times.length === 0) return -1
  let lo = 0
  let hi = times.length - 1
  while (hi - lo > 1) {
    const mid = (lo + hi) >> 1
    if (times[mid]! <= t) lo = mid
    else hi = mid
  }
  return Math.abs(times[lo]! - t) <= Math.abs(times[hi]! - t) ? lo : hi
}

export interface LinearFit {
  /** Change of y per unit of x. */
  slope: number
  intercept: number
  r2: number
}

/** Ordinary least squares of y on x; null with fewer than two distinct x. */
export function linearFit(xs: readonly number[], ys: readonly number[]): LinearFit | null {
  const n = Math.min(xs.length, ys.length)
  if (n < 2) return null
  let meanX = 0
  let meanY = 0
  for (let i = 0; i < n; i++) { meanX += xs[i]!; meanY += ys[i]! }
  meanX /= n
  meanY /= n
  let sxx = 0
  let sxy = 0
  let syy = 0
  for (let i = 0; i < n; i++) {
    const dx = xs[i]! - meanX
    const dy = ys[i]! - meanY
    sxx += dx * dx
    sxy += dx * dy
    syy += dy * dy
  }
  if (sxx === 0) return null
  const slope = sxy / sxx
  return { slope, intercept: meanY - slope * meanX, r2: syy === 0 ? 0 : (sxy * sxy) / (sxx * syy) }
}

/** Mean of the finite entries and how many there were; `value` is null when none was reported. */
export function meanOf(values: ReadonlyArray<number | null | undefined>): { value: number | null; n: number } {
  let sum = 0
  let n = 0
  for (const v of values) {
    if (typeof v !== 'number' || !Number.isFinite(v)) continue
    sum += v
    n++
  }
  return { value: n > 0 ? sum / n : null, n }
}
