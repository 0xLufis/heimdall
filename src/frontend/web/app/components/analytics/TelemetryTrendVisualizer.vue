<script setup lang="ts">
import { SearchableSelect } from '~/components/ui/searchable-select'
import { ref, computed, watch, onMounted } from 'vue'
import {
  describeFit, describeGaps, describeOutlierMethod, isBucketed, outlierLegend, rangeForSource, serverFit, toChartGaps, toChartPoints,
  trendCoverageText, trendRanges, trendSourceDescription, trendUnitNoun,
  type OutlierDetection, type TrendGapInput, type TrendRange, type TrendRegression
} from '~/utils/trendSeries'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { formatValue } from '~/utils/chartScale'
import TimeSeriesChart, { type TimeSeriesPoint } from '~/components/charts/TimeSeriesChart.vue'
import { Badge } from '~/components/ui/badge'
import { TrendingUp, RefreshCw, ShieldAlert } from 'lucide-vue-next'
import { asFetchError } from '~/utils/fetchError'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { Skeleton } from '~/components/ui/skeleton'

export interface TelemetryPoint {
  timestamp: string
  /** The minute average, the bucket mean or the raw sample. */
  value: number
  isAnomaly: boolean
  /** Robust score: distance from the rolling median in robust standard deviations. */
  zScore: number
  /** Lowest / highest value inside the minute or bucket; null for raw samples. */
  min?: number | null
  max?: number | null
  /** Minutes inside a bucket. */
  count?: number | null
}

export interface AnomalyDetail {
  timestamp: string
  metric: string
  value: number
  expectedValue: number
  zScore: number
  severity: string
  description: string
}

/**
 * Mirrors the backend `RollingTrendsDto`. The regression is the server's, fitted against time
 * (`slopePerHour`, `interceptAt`, `changeOverWindow`, see `TrendRegression`); the client fits nothing.
 */
export interface TrendStatistics extends TrendRegression {
  linearRegressionSlope: number
  linearRegressionIntercept: number
  r2Score: number
  movingAverageWindow: number
  movingAverages: number[]
  upperStdDevCorridor: number[]
  lowerStdDevCorridor: number[]
  trendDirection: 'Stable' | 'DriftingUp' | 'DriftingDown' | 'Volatile'
}

export interface TrendMetricOption {
  key: string
  name: string
  unit: string
  sampleCount: number
  /** True when the value 0 of this metric means "no measurement" (cycle time of a stopped station). */
  zeroMeansNoMeasurement?: boolean
}

/** Mirrors the backend `MachineTrendSeriesDto` (GET /api/analytics/trends). */
export interface TrendSeriesData {
  machineId: string
  metricName: string
  metricKey?: string
  unit: string
  /** Target the station itself reports for the metric; null when it reports none. */
  nominalValue: number | null
  upperTolerance: number | null
  lowerTolerance: number | null
  points: TelemetryPoint[]
  detectedAnomalies: AnomalyDetail[]
  statisticalTrends?: TrendStatistics | null
  /** Samples the backend keeps per station metric, and how many of them exist right now. */
  bufferCapacity?: number
  bufferedSampleCount?: number
  bufferedFrom?: string | null
  bufferedTo?: string | null
  /** Station metrics that currently have buffered samples. */
  availableMetrics?: TrendMetricOption[]
  /** `history`: per-minute aggregates (counts are minutes); `buffer`: in-memory samples. */
  source?: 'history' | 'buffer'
  /** Spacing of the points in seconds: 60 for minute history, the bucket size when a long window was bucketed; null for raw samples. */
  resolutionSeconds?: number | null
  /** What one point is: `minute`, `bucket` (mean / min / max of `resolutionSeconds`) or `raw`. */
  aggregation?: 'minute' | 'bucket' | 'raw' | string
  /** Minutes the statistics were computed over (before bucketing). */
  measurementCount?: number
  zeroMeansNoMeasurement?: boolean
  /** Stored minutes left out because their value 0 means no measurement. */
  excludedPointCount?: number
  /** Stretches without a measurement: `stopped` or `noData` (at most 200 listed; `gapCount` is the total). */
  gaps?: TrendGapInput[]
  gapCount?: number
  /** Outliers found (`detectedAnomalies` lists the 200 most extreme). */
  detectedAnomalyCount?: number
  outlierDetection?: OutlierDetection | null
}

const props = defineProps<{
  initialMachineId?: string
}>()

const activeMachineId = ref<string>(props.initialMachineId || '')
// One cycle-time metric: `cycle_time_s` (the server reads it from seconds or milliseconds history).
const activeMetric = ref<string>('cycle_time_s')
// The windows depend on the source: stored minute history (hours / days) or the in-memory buffer.
const activeRange = ref<TrendRange>('8h')
const showLinearTrend = ref(true)
const showCorridor = ref(true)
const showMovingAverage = ref(true)
const isLoading = ref(false)

const emptySeries = (): TrendSeriesData => ({
  machineId: '',
  metricName: '',
  unit: '',
  nominalValue: null,
  upperTolerance: null,
  lowerTolerance: null,
  points: [],
  detectedAnomalies: [],
  statisticalTrends: null,
  availableMetrics: []
})
const trendData = ref<TrendSeriesData>(emptySeries())
const RANGES = computed(() => trendRanges(trendData.value))
const hasLoaded = ref(false)
const loadError = ref<string | null>(null)

// When and for which range the drawn series was fetched (the chart's time window).
const loadedAt = ref<number | null>(null)
const loadedRange = ref<TrendRange>('8h')

// Real machines from the tenant-scoped machine registry (no hardcoded demo ids).
const machinesList = ref<{ id: string; name: string }[]>([])
const loadMachines = async () => {
  try {
    const res = await $fetch<any>('/api/machines')
    const list: any[] = Array.isArray(res) ? res : (res?.machines ?? res?.items ?? [])
    machinesList.value = list
      .filter(m => m?.id && m.status !== 'decommissioned')
      .map(m => ({ id: String(m.id), name: [m.customIdentifier, m.displayName || m.name].filter(Boolean).join(' · ') }))
    if (!activeMachineId.value && machinesList.value.length > 0) activeMachineId.value = machinesList.value[0]!.id
  } catch {
    machinesList.value = []
  }
}

const fetchTrends = async () => {
  if (!activeMachineId.value) return
  isLoading.value = true
  try {
    const data = await $fetch<TrendSeriesData>(`/api/analytics/trends`, {
      params: {
        machineId: activeMachineId.value,
        metric: activeMetric.value,
        range: activeRange.value
      }
    })
    if (!data || !Array.isArray(data.points)) throw new Error('Unexpected trend response')
    trendData.value = { ...emptySeries(), ...data }
    loadedAt.value = Date.now()
    loadedRange.value = activeRange.value
    loadError.value = null
    // A range the source does not offer (e.g. 8h on the buffer) moves to that source's default.
    const fitted = rangeForSource(activeRange.value, data)
    if (fitted !== activeRange.value) activeRange.value = fitted
    // The station may not report the selected metric: move to one it does report.
    // An alias answers under its real key: follow it so the tab is marked.
    const available = data.availableMetrics ?? []
    if (available.length > 0 && !available.some(m => m.key === activeMetric.value)) {
      activeMetric.value = (data.metricKey && available.some(m => m.key === data.metricKey)) ? data.metricKey : available[0]!.key
    }
  } catch (caught) {
    const err = asFetchError(caught)
    trendData.value = { ...emptySeries(), machineId: activeMachineId.value }
    loadError.value = err?.data?.message || err?.statusMessage || err?.message || 'Trend data is unavailable'
  } finally {
    hasLoaded.value = true
    isLoading.value = false
  }
}

watch([activeMachineId, activeMetric, activeRange], () => {
  fetchTrends()
})

// The chart area is a skeleton until the station list and the first series have loaded (or failed);
// metric and range changes keep the drawn chart with the spinning refresh icon.
const { showSkeleton: chartFirstLoad, track: trackInitialLoad } = useInitialLoad()

onMounted(() => trackInitialLoad((async () => {
  await loadMachines()
  await fetchTrends()
})()))

const metricTabs = computed<TrendMetricOption[]>(() => trendData.value.availableMetrics ?? [])
const hasPoints = computed(() => trendData.value.points.length > 0)
const coverageText = computed(() => trendCoverageText(trendData.value))
const sourceDescription = computed(() => trendSourceDescription(trendData.value))
const unitNoun = computed(() => trendUnitNoun(trendData.value))

// ── chart inputs ───────────────────────────────────────────────────────────
const RANGE_MS: Record<string, number> = {
  '5m': 5 * 60_000, '15m': 15 * 60_000, '1h': 3_600_000, '8h': 8 * 3_600_000, '24h': 24 * 3_600_000, '7d': 7 * 24 * 3_600_000
}

const chartPoints = computed<TimeSeriesPoint[]>(() => toChartPoints(trendData.value.points))

/** The selected window ending when the series was fetched, so missing or old data shows as empty time. */
const chartWindow = computed(() => {
  const span = RANGE_MS[loadedRange.value]
  if (!span || !loadedAt.value) return { from: null, to: null }
  return { from: loadedAt.value - span, to: loadedAt.value }
})

const stats = computed(() => trendData.value.statisticalTrends ?? null)
const aligned = (list: number[] | undefined | null) =>
  list && list.length === chartPoints.value.length && list.length > 0 ? list : null
const movingAverages = computed(() => aligned(stats.value?.movingAverages))
const corridorUpper = computed(() => aligned(stats.value?.upperStdDevCorridor))
const corridorLower = computed(() => aligned(stats.value?.lowerStdDevCorridor))
const movingAverageLabel = computed(() => `Moving average (${stats.value?.movingAverageWindow || 5} pt)`)

// The server's regression against time (slopePerHour, interceptAt, changeOverWindow): drawn as sent.
const fit = computed(() => serverFit(stats.value))
const fitText = computed(() => fit.value ? describeFit(fit.value, trendData.value.unit) : null)

// Summary statistics
// Null without samples: the summary then says "No data" instead of repeating a target.
const currentVal = computed<number | null>(() => {
  const pts = trendData.value.points
  return pts.length ? pts[pts.length - 1]!.value : null
})
const latestAt = computed(() => {
  const last = chartPoints.value[chartPoints.value.length - 1]
  return last ? new Date(last.t).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }) : null
})

// Bucketed windows carry each bucket's lowest and highest minute: drawn as a band behind the mean line.
const bucketed = computed(() => isBucketed(trendData.value))
const chartGaps = computed(() => toChartGaps(trendData.value.gaps))
const gapsText = computed(() => describeGaps(chartGaps.value, trendData.value.gapCount))
const hasStops = computed(() => chartGaps.value.some(g => g.reason === 'stopped'))
const hasMissing = computed(() => chartGaps.value.some(g => g.reason === 'noData'))
const outlierCount = computed(() => trendData.value.detectedAnomalyCount ?? trendData.value.detectedAnomalies.length)
const outlierMethodText = computed(() => describeOutlierMethod(trendData.value.outlierDetection))
const outlierLegendText = computed(() => outlierLegend(trendData.value.outlierDetection))
const RANGE_OPTIONS = computed(() => RANGES.value.map(r => ({ value: r.key, label: r.label })))

const meanVal = computed<number | null>(() => {
  const pts = trendData.value.points
  if (!pts.length) return null
  return pts.reduce((acc, p) => acc + p.value, 0) / pts.length
})
const shownOutliers = computed(() =>
  [...trendData.value.detectedAnomalies].sort((a, b) => Math.abs(b.zScore) - Math.abs(a.zScore)).slice(0, 3)
)
const outlierTime = (iso: string) =>
  new Date(iso).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
const withUnit = (value: number | null | undefined) => `${formatValue(value)}${trendData.value.unit ? ` ${trendData.value.unit}` : ''}`
</script>

<template>
  <div class="bg-card border border-border rounded-lg p-6 space-y-6">
    <!-- Header Controls: Machine Selector, Recipe Selector & Time Range -->
    <div class="flex flex-col lg:flex-row lg:items-center justify-between gap-4">
      <div class="space-y-1">
        <div class="flex items-center gap-2">
          <TrendingUp class="w-4 h-4 text-primary" />
          <h3 class="text-base font-semibold text-foreground">Metric Trends</h3>
          <Badge
            v-if="trendData.statisticalTrends"
            variant="outline"
            :class="{
              'border-emerald-500/30 text-emerald-600 dark:text-emerald-400 bg-emerald-500/10': trendData.statisticalTrends.trendDirection === 'Stable',
              'border-amber-500/30 text-amber-600 dark:text-amber-400 bg-amber-500/10': trendData.statisticalTrends.trendDirection === 'DriftingUp' || trendData.statisticalTrends.trendDirection === 'DriftingDown',
              'border-rose-500/30 text-rose-600 dark:text-rose-400 bg-rose-500/10': trendData.statisticalTrends.trendDirection === 'Volatile'
            }"
            class="text-xs px-2 py-0.5"
          >
            {{ trendData.statisticalTrends.trendDirection }}
          </Badge>
        </div>
        <p class="text-xs text-muted-foreground">
          One station metric over time, with a moving average, a ±1.5σ band and the linear fit against time.
          {{ sourceDescription }}
        </p>
      </div>

      <!-- Machine Selector & Time Window Tabs -->
      <div class="flex flex-wrap items-center gap-2 min-w-0">
        <SearchableSelect
          v-model="activeMachineId"
          aria-label="Station"
          :options="machinesList.map(m => ({ id: m.id, label: m.name }))"
          size="sm"
          class="max-w-full min-w-0"
        />

        <SegmentedControl v-model="activeRange" :options="RANGE_OPTIONS" aria-label="Time window" size="sm" data-testid="trend-range" />

        <button
          type="button"
          @click="fetchTrends"
          class="p-2 rounded-lg bg-background hover:bg-muted border border-border text-muted-foreground hover:text-foreground transition-colors cursor-pointer"
          title="Refresh Timeseries Data"
        >
          <RefreshCw :class="{ 'animate-spin': isLoading }" class="w-3.5 h-3.5" />
        </button>
      </div>
    </div>

    <!-- Metric tabs: the metrics this station has buffered samples for -->
    <div class="flex items-center gap-2 border-b border-border pb-3 overflow-x-auto text-xs font-medium">
      <button
        v-for="m in metricTabs"
        :key="m.key"
        type="button"
        @click="activeMetric = m.key"
        :class="activeMetric === m.key ? 'bg-muted text-foreground border-border font-semibold' : 'bg-background text-muted-foreground border-border hover:text-foreground hover:bg-muted/40'"
        class="px-3.5 py-1.5 rounded-lg border transition-colors shrink-0 flex items-center gap-1.5 cursor-pointer"
      >
        <span>{{ m.name }}<template v-if="m.unit"> ({{ m.unit }})</template></span>
      </button>
      <span v-if="hasLoaded && metricTabs.length === 0" class="text-muted-foreground font-normal" data-testid="trend-no-metrics">
        {{ loadError ? `Trend data could not be loaded: ${loadError}.` : 'This station has no telemetry for any metric yet.' }}
      </span>
    </div>

    <!-- Legend: the series and its overlays; the overlays can be switched off -->
    <div class="flex flex-wrap items-center justify-between gap-x-6 gap-y-2 text-xs">
      <div class="flex flex-wrap items-center gap-x-4 gap-y-1.5 text-muted-foreground" data-testid="trend-legend">
        <span class="flex items-center gap-1.5 text-foreground">
          <span class="w-4 h-0.5 rounded-full" style="background: var(--viz-series-1)" />
          <span>{{ trendData.metricName || 'Metric' }}<template v-if="hasPoints"> ({{ trendUnitNoun(trendData) }})</template></span>
        </span>
        <label class="flex items-center gap-1.5 cursor-pointer select-none hover:text-foreground">
          <input type="checkbox" v-model="showMovingAverage" class="rounded border-border" />
          <span class="w-4 h-0.5 rounded-full" style="background: var(--viz-series-2)" />
          <span>{{ movingAverageLabel }}</span>
        </label>
        <label class="flex items-center gap-1.5 cursor-pointer select-none hover:text-foreground">
          <input type="checkbox" v-model="showCorridor" class="rounded border-border" />
          <span class="w-4 h-2.5 rounded-xs" style="background: var(--viz-band)" />
          <span>±1.5σ around the moving average</span>
        </label>
        <label class="flex items-center gap-1.5 cursor-pointer select-none hover:text-foreground">
          <input type="checkbox" v-model="showLinearTrend" class="rounded border-border" />
          <span class="w-4 border-t-2 border-dashed border-foreground" />
          <span>Linear fit</span>
        </label>
        <span v-if="bucketed" class="flex items-center gap-1.5" data-testid="trend-legend-range">
          <span class="w-4 h-2.5 rounded-xs" style="background: var(--viz-series-1); opacity: 0.3" />
          <span>Lowest – highest minute of each bucket</span>
        </span>
        <span class="flex items-center gap-1.5" data-testid="trend-legend-outlier">
          <span class="size-2 rounded-full" style="background: var(--viz-critical)" />
          <span>{{ outlierLegendText }}</span>
        </span>
        <span v-if="hasStops" class="flex items-center gap-1.5" data-testid="trend-legend-stopped">
          <span class="w-4 h-2.5 rounded-xs bg-muted-foreground/20" />
          <span>Stopped (no measurement)</span>
        </span>
        <span v-if="hasMissing" class="flex items-center gap-1.5" data-testid="trend-legend-nodata">
          <svg width="16" height="10" viewBox="0 0 16 10" aria-hidden="true" class="rounded-xs"><path d="M-2 10L8 0M3 10L13 0M8 10L18 0" class="stroke-muted-foreground/60" stroke-width="1.5" fill="none" /></svg>
          <span>No data stored</span>
        </span>
      </div>

      <div class="text-xs text-muted-foreground flex items-center gap-3 flex-wrap">
        <span v-if="coverageText" data-testid="trend-coverage">{{ coverageText }}</span>
        <span v-if="gapsText" data-testid="trend-gaps">{{ gapsText }}</span>
        <span v-if="fitText" data-testid="trend-fit">{{ fitText }}</span>
      </div>
    </div>

    <!-- Chart -->
    <div class="relative" :class="{ 'opacity-60': isLoading && hasPoints }">
      <TimeSeriesChart
        :points="chartPoints"
        :label="trendData.metricName || 'Value'"
        :unit="trendData.unit"
        :from="chartWindow.from"
        :to="chartWindow.to"
        :resolution-ms="trendData.resolutionSeconds ? trendData.resolutionSeconds * 1000 : null"
        :moving-average="showMovingAverage ? movingAverages : null"
        :moving-average-label="movingAverageLabel"
        :band-upper="showCorridor ? corridorUpper : null"
        :band-lower="showCorridor ? corridorLower : null"
        band-label="±1.5σ"
        :fit="showLinearTrend ? fit : null"
        :range-band="bucketed"
        range-label="Lowest – highest minute"
        :gaps="chartGaps"
        :reference="trendData.nominalValue"
        reference-label="Station target"
        :height="300"
      />

      <div v-if="chartFirstLoad" class="absolute inset-0 p-2" role="status" aria-busy="true" data-testid="trend-chart-skeleton">
        <span class="sr-only">Loading trend data...</span>
        <Skeleton class="size-full" />
      </div>

      <div
        v-if="hasLoaded && !hasPoints"
        class="absolute inset-0 flex items-center justify-center text-xs text-muted-foreground text-center px-6"
        data-testid="trend-no-data"
      >
        {{ trendData.bufferedSampleCount
          ? `No ${trendUnitNoun(trendData, false)} of this metric falls inside the selected window.`
          : `No ${unitNoun} exist for this station and metric.` }}
      </div>
    </div>

    <!-- Summary Metrics Bar & Detected Anomalies -->
    <div class="grid grid-cols-2 md:grid-cols-4 gap-3 pt-2 text-xs">
      <div class="p-3 rounded-lg bg-muted/30 border border-border space-y-0.5">
        <span class="text-muted-foreground block text-xs">Latest {{ trendUnitNoun(trendData, false) }}</span>
        <template v-if="currentVal !== null">
          <span class="text-foreground font-medium text-sm">{{ withUnit(currentVal) }}</span>
          <span v-if="latestAt" class="block text-xs text-muted-foreground">{{ latestAt }}</span>
        </template>
        <span v-else class="text-muted-foreground text-sm">No data</span>
      </div>
      <div class="p-3 rounded-lg bg-muted/30 border border-border space-y-0.5">
        <span class="text-muted-foreground block text-xs">Mean of shown {{ unitNoun }} (μ)</span>
        <span v-if="meanVal !== null" class="text-foreground font-medium text-sm">{{ withUnit(meanVal) }}</span>
        <span v-else class="text-muted-foreground text-sm">No data</span>
      </div>
      <div class="p-3 rounded-lg bg-muted/30 border border-border space-y-0.5">
        <span class="text-muted-foreground block text-xs">Station target</span>
        <span v-if="trendData.nominalValue != null" class="text-foreground font-medium text-sm">{{ withUnit(trendData.nominalValue) }}</span>
        <span v-else class="text-muted-foreground text-sm">Not reported</span>
      </div>
      <div class="p-3 rounded-lg bg-muted/30 border border-border space-y-0.5">
        <span class="text-muted-foreground block text-xs">Outliers (rolling median)</span>
        <span v-if="hasPoints" class="text-foreground font-medium text-sm" data-testid="trend-outlier-count">{{ outlierCount }} in {{ (trendData.measurementCount ?? trendData.points.length).toLocaleString('en-US') }} {{ trendData.measurementCount != null && trendData.source === 'history' ? 'measured minutes' : unitNoun }}</span>
        <span v-else class="text-muted-foreground text-sm">No data</span>
      </div>
    </div>

    <!-- How outliers are found, and the most extreme ones of the window, as text -->
    <div
      v-if="hasPoints"
      class="p-4 rounded-lg border border-border space-y-2 text-xs"
      data-testid="trend-outliers"
    >
      <div class="flex flex-wrap items-center gap-2 text-foreground font-medium text-[13px]">
        <ShieldAlert class="w-4 h-4 text-muted-foreground" />
        <span>{{ outlierCount === 0 ? 'No outliers in this window' : `${outlierCount} ${outlierCount === 1 ? 'outlier' : 'outliers'} in this window` }}</span>
        <span v-if="outlierCount > shownOutliers.length && shownOutliers.length" class="font-normal text-muted-foreground">
          the {{ shownOutliers.length }} most extreme below
        </span>
      </div>
      <p class="text-muted-foreground max-w-prose" data-testid="trend-outlier-method">{{ outlierMethodText }}</p>
      <p v-if="trendData.zeroMeansNoMeasurement && trendData.excludedPointCount" class="text-muted-foreground" data-testid="trend-excluded">
        {{ trendData.excludedPointCount.toLocaleString('en-US') }} stored {{ trendData.excludedPointCount === 1 ? 'minute reports' : 'minutes report' }} 0 for this metric, which means the station was not producing: they are left out of the line, the statistics and the outliers, and marked as stopped.
      </p>
      <p v-for="a in shownOutliers" :key="a.timestamp" class="text-muted-foreground">
        <span class="text-foreground">{{ outlierTime(a.timestamp) }}</span>
        · {{ withUnit(a.value) }}, {{ formatValue(Math.abs(a.zScore)) }} robust σ {{ a.zScore < 0 ? 'below' : 'above' }} the rolling median of {{ withUnit(a.expectedValue) }}
      </p>
    </div>
  </div>
</template>
