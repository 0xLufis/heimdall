<script setup lang="ts">
import { computed, ref, useId } from 'vue'
import { useElementWidth } from '~/composables/useElementWidth'
import {
  decimateMinMax, formatTick, formatTimeSpan, formatValue, limitTicks, lineScale, medianInterval, nearestIndex, scaleLinear,
  splitAtGaps, tickCountForHeight, timeTickLabels, timeTicks, utcOffsetLabel
} from '~/utils/chartScale'

/**
 * One measured series over real time, with optional statistical overlays.
 *
 * - x is time: points sit where they were measured, and a hole in the data is a hole in the line.
 * - y is one axis with round ticks and the unit; overlays share it. The number of ticks follows
 *   the plot height (2 to 3 on an 80 px chart), so labels never overprint.
 * - Points that carry `min` / `max` (a minute or a bucket of minutes) can show that range as a band
 *   behind the mean line (`rangeBand`).
 * - `gaps` are stretches the source says have no measurement: the line breaks there, and the stretch
 *   is marked: a stopped station as a solid tint, missing data as hatching.
 * - Hover / arrow keys move a crosshair that snaps to the nearest point; one tooltip lists every
 *   value at that time.
 * - Colours are the `--viz-*` roles (series marks only); all text uses the text tokens.
 */
export interface TimeSeriesPoint {
  /** Epoch milliseconds. */
  t: number
  value: number
  /** Marked as an outlier (drawn as a dot in the critical colour, explained in the tooltip). */
  flagged?: boolean
  /** Extra tooltip line for a flagged point, e.g. "z = −3.8". */
  note?: string
  /** Lowest / highest value inside the point's minute or bucket (drawn as a band with `rangeBand`). */
  min?: number
  max?: number
  /** Measurements inside the point's bucket (tooltip). */
  count?: number
}

export interface TimeSeriesGap {
  /** Epoch milliseconds: first instant without a measurement, and the first with one again. */
  from: number
  to: number
  /** `stopped`: the station was not producing (no measurement to take); `noData`: nothing was stored. */
  reason: 'stopped' | 'noData'
}

export interface TimeSeriesFit {
  /** Value of the fitted line at `fromT` and `toT`. */
  fromT: number
  fromValue: number
  toT: number
  toValue: number
}

const props = withDefaults(defineProps<{
  points: TimeSeriesPoint[]
  /** What the series is, for the tooltip row and the accessible name. */
  label: string
  unit?: string
  /** Time window the chart covers; defaults to the data's own extent. */
  from?: number | null
  to?: number | null
  /** Expected spacing of the points (ms); a gap of more than 2.5 × this breaks the line. */
  resolutionMs?: number | null
  /** Per-point overlays, index-aligned with `points`. */
  movingAverage?: Array<number | null> | null
  movingAverageLabel?: string
  bandUpper?: number[] | null
  bandLower?: number[] | null
  bandLabel?: string
  fit?: TimeSeriesFit | null
  reference?: number | null
  referenceLabel?: string
  /** Draw each point's `min` – `max` as a band behind the line (bucketed series). */
  rangeBand?: boolean
  rangeLabel?: string
  /** Stretches without a measurement: the line breaks and the stretch is marked by its reason. */
  gaps?: TimeSeriesGap[] | null
  height?: number
}>(), {
  unit: '',
  from: null,
  to: null,
  resolutionMs: null,
  movingAverage: null,
  movingAverageLabel: 'Moving average',
  bandUpper: null,
  bandLower: null,
  bandLabel: 'Band',
  fit: null,
  reference: null,
  referenceLabel: 'Target',
  rangeBand: false,
  rangeLabel: 'Lowest – highest',
  gaps: null,
  height: 280
})

const root = ref<HTMLElement | null>(null)
const width = useElementWidth(root, 800)
const uid = useId()

const PAD = { top: 22, right: 16, bottom: 40, left: 52 }
const plot = computed(() => ({
  left: PAD.left,
  right: Math.max(PAD.left + 40, width.value - PAD.right),
  top: PAD.top,
  bottom: props.height - PAD.bottom
}))
const plotWidth = computed(() => plot.value.right - plot.value.left)

const times = computed(() => props.points.map(p => p.t))
const values = computed(() => props.points.map(p => p.value))
const hasPoints = computed(() => props.points.length > 0)
/** The min – max band is drawn only when every point carries its range. */
const showRange = computed(() => props.rangeBand && props.points.length > 0
  && props.points.every(p => typeof p.min === 'number' && typeof p.max === 'number' && Number.isFinite(p.min) && Number.isFinite(p.max)))

const xDomain = computed<[number, number]>(() => {
  const first = times.value[0]
  const last = times.value[times.value.length - 1]
  let from = props.from ?? first ?? 0
  let to = props.to ?? last ?? 1
  if (first !== undefined && first < from) from = first
  if (last !== undefined && last > to) to = last
  if (!(to > from)) { from -= 30_000; to += 30_000 }
  return [from, to]
})

const yScale = computed(() => {
  const all = [...values.value]
  if (typeof props.reference === 'number' && Number.isFinite(props.reference)) all.push(props.reference)
  if (showRange.value) for (const p of props.points) { all.push(p.min!, p.max!) }
  const neverNegative = all.every(v => v >= 0)
  // The band is part of the picture, so the axis makes room for it; but a band computed around a
  // quantity that cannot be negative does not drag the axis below zero.
  const upper = props.bandUpper?.length === props.points.length ? props.bandUpper : null
  const lower = props.bandLower?.length === props.points.length ? props.bandLower : null
  if (upper && lower && upper.length > 0) {
    const top = Math.max(...upper)
    const bottom = Math.min(...lower)
    if (Number.isFinite(top)) all.push(top)
    if (Number.isFinite(bottom)) all.push(neverNegative ? Math.max(0, bottom) : bottom)
  }
  // A percentage cannot leave 0 – 100 unless the data itself does.
  const bounded = props.unit === '%' && values.value.every(v => v >= 0 && v <= 100)
  if (bounded) for (let i = 0; i < all.length; i++) all[i] = Math.min(100, Math.max(0, all[i]!))
  // As many ticks as the plot height can carry without their labels touching.
  const target = tickCountForHeight(props.height - PAD.top - PAD.bottom)
  return limitTicks(lineScale(all, { floor: bounded ? 0 : undefined, ceiling: bounded ? 100 : undefined, target: Math.max(1, target - 1) }), target)
})

const x = computed(() => scaleLinear(xDomain.value[0], xDomain.value[1], plot.value.left, plot.value.right))
const y = computed(() => scaleLinear(yScale.value.min, yScale.value.max, plot.value.bottom, plot.value.top))

const yTicks = computed(() => yScale.value.ticks.map(value => ({ value, y: y.value(value), label: formatTick(value, yScale.value) })))
const timeAxis = computed(() => timeTicks(xDomain.value[0], xDomain.value[1], Math.max(2, Math.floor(plotWidth.value / 110))))
const xTicks = computed(() => timeTickLabels(timeAxis.value).map(tick => ({ ...tick, x: x.value(tick.t) })))
const zone = computed(() => utcOffsetLabel())

// Runs of points without a hole; each is drawn as its own line.
const maxGap = computed(() => 2.5 * (props.resolutionMs ?? medianInterval(times.value) ?? Infinity))
/**
 * Runs of points drawn as one line each: split where the spacing says a point is missing, and where
 * the source names a gap (stopped / no data) that spans at least one point spacing between two points.
 */
const runs = computed(() => {
  const bySpacing = splitAtGaps(times.value, maxGap.value)
  const gaps = props.gaps ?? []
  if (!gaps.length) return bySpacing
  const spacing = props.resolutionMs ?? medianInterval(times.value) ?? 0
  const breaking = gaps.filter(g => g.to - g.from >= spacing)
  if (!breaking.length) return bySpacing
  const out: Array<[number, number]> = []
  for (const [start, end] of bySpacing) {
    let from = start
    for (let i = start; i < end; i++) {
      const a = times.value[i]!
      const b = times.value[i + 1]!
      if (breaking.some(g => g.from < b && g.to > a)) { out.push([from, i]); from = i + 1 }
    }
    out.push([from, end])
  }
  return out
})

/** The named gaps as rectangles over the plot height, clipped to the time window. */
const gapMarks = computed(() => (props.gaps ?? []).flatMap((g) => {
  const from = Math.max(g.from, xDomain.value[0])
  const to = Math.min(g.to, xDomain.value[1])
  if (!(to > from)) return []
  const left = x.value(from)
  const span = x.value(to) - left
  // A stretch narrower than half a pixel cannot be shown: hundreds of short stops would otherwise
  // paint the whole plot grey. The caller's summary ("144 stops (5 h 40 min)") still counts them.
  if (span < 0.5) return []
  const width = Math.max(1, span)
  const at = (t: number) => new Date(t).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
  return [{
    key: `${g.reason}-${g.from}`,
    reason: g.reason,
    x: left,
    width,
    title: `${g.reason === 'stopped' ? 'Stopped (no measurement)' : 'No data stored'}: ${at(g.from)} – ${at(g.to)} · ${formatTimeSpan(g.to - g.from)}`
  }]
}))

const round = (n: number) => Math.round(n * 10) / 10
const pathOf = (indices: number[], valueAt: (i: number) => number | null | undefined): string => {
  let d = ''
  let pen = false
  for (const i of indices) {
    const v = valueAt(i)
    if (typeof v !== 'number' || !Number.isFinite(v)) { pen = false; continue }
    d += `${pen ? 'L' : 'M'}${round(x.value(times.value[i]!))} ${round(y.value(v))}`
    pen = true
  }
  return d
}

// More points than pixels: each run keeps, per pixel column, its first / lowest / highest / last point.
// Every drawn series is thinned by its own values, so an overlay keeps its own peaks.
const columns = computed(() => Math.max(1, Math.round(plotWidth.value)))
const thinned = (series: ReadonlyArray<number | null>) => runs.value.map(([start, end]) => {
  const share = Math.max(1, Math.round(columns.value * ((times.value[end]! - times.value[start]!) / (xDomain.value[1] - xDomain.value[0]))))
  return decimateMinMax(times.value, series as number[], start, end, share)
})
const overlay = (series: Array<number | null> | number[] | null | undefined) =>
  series && series.length === props.points.length && series.length > 0 ? series : null

const seriesPath = computed(() => thinned(values.value).map(indices => pathOf(indices, i => values.value[i])).join(''))
/** Runs of a single point have no line: they are drawn as a dot so one sample is still visible. */
const lonePoints = computed(() => runs.value.filter(([s, e]) => s === e).map(([s]) => props.points[s]!))

const averagePath = computed(() => {
  const ma = overlay(props.movingAverage)
  return ma ? thinned(ma).map(indices => pathOf(indices, i => ma[i])).join('') : ''
})

const bandPath = computed(() => {
  const upper = overlay(props.bandUpper)
  const lower = overlay(props.bandLower)
  if (!upper || !lower) return ''
  const tops = thinned(upper)
  const bottoms = thinned(lower)
  return tops.map((indices, run) => {
    if (indices.length < 2) return ''
    const top = pathOf(indices, i => upper[i])
    const bottom = pathOf([...bottoms[run]!].reverse(), i => lower[i]).replace(/^M/, 'L')
    return top && bottom ? `${top}${bottom}Z` : ''
  }).join('')
})

/** Each run's min – max envelope (bucketed series), thinned like the line. */
const rangePath = computed(() => {
  if (!showRange.value) return ''
  const highs = props.points.map(p => p.max!)
  const lows = props.points.map(p => p.min!)
  const tops = thinned(highs)
  const bottoms = thinned(lows)
  return tops.map((indices, run) => {
    if (indices.length < 2) return ''
    const top = pathOf(indices, i => highs[i])
    const bottom = pathOf([...bottoms[run]!].reverse(), i => lows[i]).replace(/^M/, 'L')
    return top && bottom ? `${top}${bottom}Z` : ''
  }).join('')
})

const fitLine = computed(() => props.fit
  ? { x1: x.value(props.fit.fromT), y1: y.value(props.fit.fromValue), x2: x.value(props.fit.toT), y2: y.value(props.fit.toValue) }
  : null)

const flagged = computed(() => props.points.filter(p => p.flagged))
const referenceY = computed(() =>
  typeof props.reference === 'number' && Number.isFinite(props.reference) ? y.value(props.reference) : null)

// ── hover / keyboard readout ───────────────────────────────────────────────
const active = ref<number | null>(null)
const activePoint = computed(() => (active.value === null ? null : props.points[active.value] ?? null))

const onPointer = (event: PointerEvent) => {
  if (!hasPoints.value || !root.value) return
  const box = root.value.getBoundingClientRect()
  const px = event.clientX - box.left
  const span = xDomain.value[1] - xDomain.value[0]
  const t = xDomain.value[0] + ((px - plot.value.left) / plotWidth.value) * span
  active.value = nearestIndex(times.value, t)
}
const onKey = (event: KeyboardEvent) => {
  if (!hasPoints.value) return
  const last = props.points.length - 1
  const step = event.shiftKey ? Math.max(1, Math.round(props.points.length / 20)) : 1
  if (event.key === 'ArrowRight') active.value = Math.min(last, (active.value ?? -1) + step)
  else if (event.key === 'ArrowLeft') active.value = Math.max(0, (active.value ?? last + 1) - step)
  else if (event.key === 'Home') active.value = 0
  else if (event.key === 'End') active.value = last
  else if (event.key === 'Escape') active.value = null
  else return
  event.preventDefault()
}

const tooltip = computed(() => {
  const point = activePoint.value
  const i = active.value
  if (!point || i === null) return null
  const px = x.value(point.t)
  const onRight = px < (plot.value.left + plot.value.right) / 2
  const at = new Date(point.t)
  return {
    x: px,
    y: y.value(point.value),
    style: onRight ? { left: `${px + 12}px` } : { right: `${width.value - px + 12}px` },
    time: at.toLocaleString(undefined, { weekday: 'short', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: (props.resolutionMs ?? 0) >= 60_000 ? undefined : '2-digit', hourCycle: 'h23' }),
    value: formatValue(point.value),
    average: props.movingAverage?.length === props.points.length ? props.movingAverage[i] : null,
    upper: props.bandUpper?.length === props.points.length ? props.bandUpper[i] : null,
    lower: props.bandLower?.length === props.points.length ? props.bandLower[i] : null,
    flagged: !!point.flagged,
    note: point.note,
    range: showRange.value ? { min: point.min!, max: point.max!, count: point.count } : null
  }
})

const summary = computed(() => {
  if (!hasPoints.value) return `${props.label}: no data.`
  const lo = Math.min(...values.value)
  const hi = Math.max(...values.value)
  const last = props.points[props.points.length - 1]!
  const unit = props.unit ? ` ${props.unit}` : ''
  return `${props.label} over time, ${props.points.length} points from ${new Date(times.value[0]!).toLocaleString()} to ${new Date(last.t).toLocaleString()}. ` +
    `Lowest ${formatValue(lo)}${unit}, highest ${formatValue(hi)}${unit}, latest ${formatValue(last.value)}${unit}. ` +
    'Use the left and right arrow keys to read single points.'
})
</script>

<template>
  <div ref="root" class="relative" :style="{ height: `${height}px` }" data-testid="time-series-chart">
    <svg
      :viewBox="`0 0 ${width} ${height}`"
      :width="width"
      :height="height"
      class="block select-none outline-none focus-visible:ring-1 focus-visible:ring-ring rounded"
      role="img"
      :aria-label="summary"
      :tabindex="hasPoints ? 0 : -1"
      @pointermove="onPointer"
      @pointerdown="onPointer"
      @pointerleave="active = null"
      @keydown="onKey"
      @blur="active = null"
    >
      <defs>
        <pattern :id="`${uid}-hatch`" width="6" height="6" patternUnits="userSpaceOnUse" patternTransform="rotate(45)">
          <line x1="0" y1="0" x2="0" y2="6" class="stroke-muted-foreground/40" stroke-width="1.5" />
        </pattern>
        <clipPath :id="`${uid}-plot`">
          <rect :x="plot.left" :y="plot.top" :width="plotWidth" :height="plot.bottom - plot.top" />
        </clipPath>
      </defs>

      <!-- Recessive grid and the y axis values (drawn only with data: an empty chart has no scale) -->
      <g v-if="hasPoints" font-size="11" class="fill-muted-foreground" style="font-variant-numeric: tabular-nums">
        <template v-for="tick in yTicks" :key="tick.value">
          <line :x1="plot.left" :x2="plot.right" :y1="tick.y" :y2="tick.y" stroke="var(--viz-grid)" stroke-width="1" />
          <text :x="plot.left - 8" :y="tick.y + 4" text-anchor="end">{{ tick.label }}</text>
        </template>
        <text v-if="unit" :x="plot.left - 8" :y="plot.top - 10" text-anchor="end">{{ unit }}</text>
      </g>

      <!-- Time axis -->
      <line :x1="plot.left" :x2="plot.right" :y1="plot.bottom" :y2="plot.bottom" stroke="var(--viz-axis)" stroke-width="1" />
      <g v-if="hasPoints" font-size="11" class="fill-muted-foreground" style="font-variant-numeric: tabular-nums">
        <template v-for="tick in xTicks" :key="tick.t">
          <line :x1="tick.x" :x2="tick.x" :y1="plot.bottom" :y2="plot.bottom + 4" stroke="var(--viz-axis)" stroke-width="1" />
          <text :x="tick.x" :y="plot.bottom + 16" text-anchor="middle">{{ tick.label }}</text>
          <text v-if="tick.date" :x="tick.x" :y="plot.bottom + 30" text-anchor="middle">{{ tick.date }}</text>
        </template>
        <text :x="plot.right" :y="plot.top - 10" text-anchor="end">Times in {{ zone }}</text>
      </g>

      <g v-if="hasPoints" :clip-path="`url(#${uid}-plot)`">
        <!-- Stretches without a measurement: stopped = solid tint, no data = hatching. -->
        <g v-if="gapMarks.length" data-testid="chart-gaps">
          <rect
            v-for="g in gapMarks" :key="g.key"
            :x="g.x" :y="plot.top" :width="g.width" :height="plot.bottom - plot.top"
            :fill="g.reason === 'stopped' ? 'currentColor' : `url(#${uid}-hatch)`"
            :class="g.reason === 'stopped' ? 'text-muted-foreground/20' : ''"
            data-testid="chart-gap" :data-reason="g.reason"
          ><title>{{ g.title }}</title></rect>
        </g>

        <path v-if="bandPath" :d="bandPath" fill="var(--viz-band)" data-testid="chart-band" />
        <path v-if="rangePath" :d="rangePath" fill="var(--viz-series-1)" fill-opacity="0.18" data-testid="chart-range" />

        <g v-if="referenceY !== null">
          <line :x1="plot.left" :x2="plot.right" :y1="referenceY" :y2="referenceY" class="stroke-muted-foreground" stroke-width="1" />
        </g>

        <path :d="seriesPath" fill="none" stroke="var(--viz-series-1)" stroke-width="2" stroke-linejoin="round" stroke-linecap="round" data-testid="chart-series" />
        <circle v-for="p in lonePoints" :key="`lone-${p.t}`" :cx="x(p.t)" :cy="y(p.value)" r="3" fill="var(--viz-series-1)" />

        <path v-if="averagePath" :d="averagePath" fill="none" stroke="var(--viz-series-2)" stroke-width="1.5" stroke-linejoin="round" stroke-linecap="round" data-testid="chart-average" />

        <!-- A fitted line is a model, not a measurement: the one place a dashed stroke is meant. -->
        <line v-if="fitLine" v-bind="fitLine" class="stroke-foreground" stroke-width="1.5" stroke-dasharray="6 4" data-testid="chart-fit" />

        <circle
          v-for="p in flagged"
          :key="`flag-${p.t}`"
          :cx="x(p.t)" :cy="y(p.value)" :r="flagged.length > 40 ? 3 : 4"
          fill="var(--viz-critical)" class="stroke-card" :stroke-width="flagged.length > 40 ? 1 : 2"
          data-testid="chart-outlier"
        />
      </g>

      <text
        v-if="hasPoints && referenceY !== null"
        :x="plot.right - 4" :y="Math.max(plot.top + 10, referenceY - 5)"
        text-anchor="end" font-size="11" class="fill-foreground stroke-card" stroke-width="4" paint-order="stroke" stroke-linejoin="round"
      >{{ referenceLabel }} {{ formatValue(reference) }}{{ unit ? ` ${unit}` : '' }}</text>

      <!-- Crosshair: snaps to the nearest point in time -->
      <g v-if="tooltip" pointer-events="none">
        <line :x1="tooltip.x" :x2="tooltip.x" :y1="plot.top" :y2="plot.bottom" class="stroke-muted-foreground" stroke-width="1" />
        <circle :cx="tooltip.x" :cy="tooltip.y" r="4" :fill="tooltip.flagged ? 'var(--viz-critical)' : 'var(--viz-series-1)'" class="stroke-card" stroke-width="2" />
      </g>
    </svg>

    <div
      v-if="tooltip"
      class="absolute top-6 pointer-events-none rounded-md border border-border bg-popover text-popover-foreground shadow-md px-2.5 py-2 text-xs min-w-[170px] space-y-1"
      :style="tooltip.style"
      role="status"
      data-testid="chart-tooltip"
    >
      <div class="text-muted-foreground">{{ tooltip.time }}</div>
      <div class="flex items-center justify-between gap-4">
        <span class="flex items-center gap-1.5 text-muted-foreground"><span class="w-3 h-0.5 rounded-full" style="background: var(--viz-series-1)" />{{ label }}</span>
        <span class="font-semibold text-foreground tabular-nums">{{ tooltip.value }}<span v-if="unit" class="font-normal text-muted-foreground ml-1">{{ unit }}</span></span>
      </div>
      <div v-if="tooltip.range" class="flex items-center justify-between gap-4" data-testid="chart-tooltip-range">
        <span class="flex items-center gap-1.5 text-muted-foreground"><span class="w-3 h-2 rounded-xs" style="background: var(--viz-series-1); opacity: 0.3" />{{ rangeLabel }}<template v-if="tooltip.range.count"> ({{ tooltip.range.count }} min)</template></span>
        <span class="font-semibold text-foreground tabular-nums">{{ formatValue(tooltip.range.min) }} – {{ formatValue(tooltip.range.max) }}</span>
      </div>
      <div v-if="typeof tooltip.average === 'number'" class="flex items-center justify-between gap-4">
        <span class="flex items-center gap-1.5 text-muted-foreground"><span class="w-3 h-0.5 rounded-full" style="background: var(--viz-series-2)" />{{ movingAverageLabel }}</span>
        <span class="font-semibold text-foreground tabular-nums">{{ formatValue(tooltip.average) }}</span>
      </div>
      <div v-if="typeof tooltip.lower === 'number' && typeof tooltip.upper === 'number'" class="flex items-center justify-between gap-4">
        <span class="flex items-center gap-1.5 text-muted-foreground"><span class="w-3 h-2 rounded-xs" style="background: var(--viz-band)" />{{ bandLabel }}</span>
        <span class="font-semibold text-foreground tabular-nums">{{ formatValue(tooltip.lower) }} – {{ formatValue(tooltip.upper) }}</span>
      </div>
      <div v-if="tooltip.flagged" class="flex items-center gap-1.5 text-foreground">
        <span class="size-2 rounded-full" style="background: var(--viz-critical)" />
        <span>Outlier<template v-if="tooltip.note"> · {{ tooltip.note }}</template></span>
      </div>
    </div>
  </div>
</template>
