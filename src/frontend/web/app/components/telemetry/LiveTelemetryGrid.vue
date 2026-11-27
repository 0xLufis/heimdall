<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { Badge } from '~/components/ui/badge'
import TelemetryMetricCard from './TelemetryMetricCard.vue'
import type { useTelemetryStream } from '~/composables/useTelemetryStream'
import { useTelemetryMetrics } from '~/composables/useTelemetryMetrics'
import { PINNABLE_METRICS } from '~/utils/pinnedTelemetry'
import type { PinnedTelemetryWidget } from '~/types/telemetryMetrics'
import { Activity, Flame, Gauge, Zap, Radio, Timer, Waves } from 'lucide-vue-next'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const props = defineProps<{
  stream: ReturnType<typeof useTelemetryStream>
  stationName?: string
  /** Station target cycle time in seconds (from the station's production KPIs), when reported. */
  targetCycleTimeSeconds?: number | null
  /** Backend machine id of the station: with it each measurement can be pinned to the overview. */
  stationId?: string | null
}>()

// Pins to the overview (kept per browser by useTelemetryMetrics); the overview reads the current values itself.
const { getPinnedWidgets, pinnedWidgetId, pinToOverview, unpinFromOverview } = useTelemetryMetrics()
const pins = ref<PinnedTelemetryWidget[]>([])
const readPins = () => { pins.value = getPinnedWidgets() }
onMounted(() => {
  readPins()
  window.addEventListener('heimdall:pinned-telemetry-changed', readPins)
})
onUnmounted(() => window.removeEventListener('heimdall:pinned-telemetry-changed', readPins))
/** The metric's name in the current language (the pin stores the English one). */
const metricLabel = (metricKey: string) => {
  const metric = PINNABLE_METRICS[metricKey]
  return metric ? t(metric.labelKey) : metricKey
}

/** Null without a station (no pin action), else whether this measurement of the station is pinned. */
const pinnedState = (metricKey: string): boolean | null => {
  const id = props.stationId
  if (!id) return null
  return pins.value.some(p => p.id === pinnedWidgetId(id, metricKey))
}
function togglePin(metricKey: string) {
  const id = props.stationId
  const metric = PINNABLE_METRICS[metricKey]
  if (!id || !metric) return
  if (pinnedState(metricKey)) unpinFromOverview(pinnedWidgetId(id, metricKey))
  else pinToOverview({ machineId: id, machineName: props.stationName || id, metricKey, metricName: metric.label, unit: metric.unit })
}

/** ISO 10816-3 zone boundaries for medium machines on rigid foundations (mm/s RMS). */
const VIBRATION_WARN_MM_S = 2.8
const VIBRATION_CRIT_MM_S = 7.1

const STATE_STYLES: Record<string, string> = {
  RUNNING: 'border-emerald-500/40 text-emerald-600 dark:text-emerald-400 bg-emerald-500/10',
  IDLE: 'border-sky-500/40 text-sky-600 dark:text-sky-400 bg-sky-500/10',
  WARNING: 'border-amber-500/40 text-amber-600 dark:text-amber-400 bg-amber-500/10',
  FAULTED: 'border-rose-500/40 text-rose-600 dark:text-rose-400 bg-rose-500/10',
  MAINTENANCE: 'border-border text-muted-foreground bg-muted'
}

const stateBadge = computed(() => {
  const state = props.stream.latestPlcState.value
  const style = STATE_STYLES[state]
  return style
    ? { label: tEnum('telemetry.state', state), class: style }
    : { label: t('telemetry.stream.noStateReported'), class: 'border-border text-muted-foreground bg-muted/40' }
})

const formatAge = (ms: number | null) => {
  if (ms === null) return ''
  if (ms < 1500) return t('telemetry.stream.ageNow')
  if (ms < 60_000) return t('telemetry.stream.ageSeconds', { count: Math.round(ms / 1000) })
  if (ms < 3_600_000) return t('telemetry.stream.ageMinutes', { count: Math.floor(ms / 60_000) })
  return t('telemetry.stream.ageHours', { count: Math.floor(ms / 3_600_000) })
}

const signalBadge = computed(() => {
  const age = formatAge(props.stream.ageMs.value)
  switch (props.stream.signalState.value) {
    case 'live':
      return { label: t('telemetry.stream.live', { age }), class: 'text-emerald-600 dark:text-emerald-400 border-emerald-500/30 bg-emerald-500/10', pulse: true }
    case 'stale':
      return { label: t('telemetry.stream.stale', { age }), class: 'text-amber-600 dark:text-amber-400 border-amber-500/30 bg-amber-500/10', pulse: false }
    case 'waiting':
      return { label: t('telemetry.stream.waiting'), class: 'text-muted-foreground border-border bg-muted/40', pulse: false }
    default:
      return { label: t('telemetry.stream.noStationSelected'), class: 'text-muted-foreground border-border bg-muted/40', pulse: false }
  }
})

const targetCycleTimeMs = computed(() =>
  typeof props.targetCycleTimeSeconds === 'number' && props.targetCycleTimeSeconds > 0
    ? props.targetCycleTimeSeconds * 1000
    : null
)

const values = computed(() => props.stream.latestValues.value)
</script>

<template>
  <div class="space-y-4">
    <!-- Stream header: which station, what state, how fresh -->
    <div class="flex items-center justify-between gap-3 flex-wrap px-1">
      <div class="flex items-center gap-3 min-w-0">
        <div class="flex items-center gap-2 min-w-0">
          <Radio class="w-4 h-4 shrink-0" :class="signalBadge.pulse ? 'text-emerald-600 dark:text-emerald-400' : 'text-muted-foreground'" />
          <span class="text-xs font-bold text-foreground truncate">
            {{ stationName || t('telemetry.stream.noStation') }}
          </span>
        </div>
        <Badge variant="outline" :class="stateBadge.class" class="text-2xs px-2 py-0.5 font-mono shrink-0">
          {{ stateBadge.label }}
        </Badge>
      </div>

      <div class="flex items-center gap-2 text-2xs font-mono text-muted-foreground">
        <span v-if="stream.sampleCount.value > 0">{{ t('telemetry.stream.samples', { count: stream.sampleCount.value }) }}</span>
        <Badge variant="outline" :class="signalBadge.class" class="text-2xs">
          {{ signalBadge.label }}
        </Badge>
      </div>
    </div>

    <!-- Machine dynamics -->
    <div class="grid grid-cols-1 sm:grid-cols-2 xl:grid-cols-3 gap-4">
      <TelemetryMetricCard
        :label="metricLabel('cycleTimeMs')"
        unit="ms"
        :digits="0"
        :value="values.cycleTimeMs"
        :pinned="pinnedState('cycleTimeMs')"
        @toggle-pin="togglePin('cycleTimeMs')"
        :buffer="stream.cycleTimeBuffer.value"
        :revision="stream.sampleCount.value"
        :stale="stream.signalState.value === 'stale'"
        :icon="Timer"
        :target="targetCycleTimeMs"
      />
      <TelemetryMetricCard
        :label="metricLabel('vibrationMmS')"
        unit="mm/s"
        :digits="2"
        :value="values.vibrationMmS"
        :pinned="pinnedState('vibrationMmS')"
        @toggle-pin="togglePin('vibrationMmS')"
        :buffer="stream.vibrationBuffer.value"
        :revision="stream.sampleCount.value"
        :stale="stream.signalState.value === 'stale'"
        :icon="Waves"
        :warn-at="VIBRATION_WARN_MM_S"
        :crit-at="VIBRATION_CRIT_MM_S"
      />
      <TelemetryMetricCard
        :label="metricLabel('spindleTempC')"
        unit="°C"
        :digits="1"
        :value="values.spindleTempC"
        :pinned="pinnedState('spindleTempC')"
        @toggle-pin="togglePin('spindleTempC')"
        :buffer="stream.temperatureBuffer.value"
        :revision="stream.sampleCount.value"
        :stale="stream.signalState.value === 'stale'"
        :icon="Flame"
      />
      <TelemetryMetricCard
        :label="metricLabel('spindleRpm')"
        unit="RPM"
        :digits="0"
        :value="values.spindleRpm"
        :pinned="pinnedState('spindleRpm')"
        @toggle-pin="togglePin('spindleRpm')"
        :buffer="stream.spindleRpmBuffer.value"
        :revision="stream.sampleCount.value"
        :stale="stream.signalState.value === 'stale'"
        :icon="Gauge"
      />
      <TelemetryMetricCard
        :label="metricLabel('powerKw')"
        unit="kW"
        :digits="2"
        :value="values.powerKw"
        :pinned="pinnedState('powerKw')"
        @toggle-pin="togglePin('powerKw')"
        :buffer="stream.powerBuffer.value"
        :revision="stream.sampleCount.value"
        :stale="stream.signalState.value === 'stale'"
        :icon="Zap"
      />
      <TelemetryMetricCard
        :label="metricLabel('frequencyHz')"
        unit="Hz"
        :digits="2"
        :value="values.frequencyHz"
        :pinned="pinnedState('frequencyHz')"
        @toggle-pin="togglePin('frequencyHz')"
        :buffer="stream.frequencyBuffer.value"
        :revision="stream.sampleCount.value"
        :stale="stream.signalState.value === 'stale'"
        :icon="Activity"
      />
    </div>
  </div>
</template>
