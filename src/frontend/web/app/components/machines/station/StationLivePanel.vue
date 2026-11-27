<script setup lang="ts">
/**
 * Live telemetry of one station on its own page: what the PLC reports now (state, freshness), the
 * production figures against their targets, and the machine dynamics with a short trend each.
 * Reads `useStationLive` (this station only). A reading that was never reported shows "—".
 *
 * Props: stationId, handle (floor-plan handle / identifier the backend also publishes under), lineId.
 */
import { computed } from 'vue'
import Sparkline from '~/components/charts/Sparkline.vue'
import PageSection from '~/components/common/PageSection.vue'
import StatusBadge, { type StatusTone } from '~/components/common/StatusBadge.vue'
import { useStationLive } from '~/composables/useStationLive'
import { formatReading, operationalState } from '~/utils/stationStatus'
import { formatSpan } from '~/utils/dashboardFormat'
import { useAppI18n } from '~/composables/useAppI18n'

const props = defineProps<{
  stationId: string
  handle?: string | null
  lineId?: string | null
}>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const { kpi, kpiLoading, kpiError, stream } = useStationLive(() => ({ stationId: props.stationId, handle: props.handle, lineId: props.lineId }))
const { latestValues, latestPlcState, signalState, ageMs, sampleCount } = stream

const state = computed(() => operationalState(latestPlcState.value !== 'OFFLINE' ? latestPlcState.value : kpi.value?.operationalStatus))
const signal = computed<{ label: string; tone: StatusTone }>(() => {
  if (signalState.value === 'live') return { label: t('machines.live.signalLive'), tone: 'ok' }
  if (signalState.value === 'stale') return { label: t('machines.live.noSampleFor', { span: formatSpan(ageMs.value ?? 0) }), tone: 'warn' }
  return { label: t('machines.live.waiting'), tone: 'neutral' }
})
const stale = computed(() => signalState.value !== 'live')
const hasAnything = computed(() => !!kpi.value?.lastTelemetryAt || sampleCount.value > 0)

interface Figure { key: string; label: string; value: string; unit: string; note?: string }

const production = computed<Figure[]>(() => {
  const k = kpi.value
  return [
    {
      key: 'oee', label: 'OEE', value: formatReading(k?.oee), unit: '%',
      note: k && (k.availability != null || k.performance != null || k.quality != null)
        ? `A ${formatReading(k.availability, 0)} · P ${formatReading(k.performance, 0)} · Q ${formatReading(k.quality, 0)}` : undefined
    },
    {
      key: 'pph', label: t('machines.live.partsPerHour'), value: formatReading(k?.partsPerHour, 0), unit: '',
      note: k?.targetPartsPerHour != null ? t('machines.live.target', { value: formatReading(k.targetPartsPerHour, 0) }) : undefined
    },
    {
      key: 'cycle', label: t('machines.live.cycleTime'), value: formatReading(k?.cycleTimeSeconds), unit: 's',
      note: k?.targetCycleTimeSeconds != null ? t('machines.live.targetSeconds', { value: formatReading(k.targetCycleTimeSeconds) }) : undefined
    },
    {
      key: 'yield', label: t('machines.live.yield'), value: formatReading(k?.yield), unit: '%',
      note: k?.scrapParts != null ? t('machines.live.scrapOf', { scrap: formatReading(k.scrapParts, 0), total: formatReading(k.totalPartsProduced, 0) }) : undefined
    }
  ]
})

const dynamics = computed(() => [
  { key: 'vibration', label: t('machines.live.vibration'), value: formatReading(latestValues.value.vibrationMmS, 2), unit: 'mm/s', buffer: stream.vibrationBuffer.value },
  { key: 'temperature', label: t('machines.live.temperature'), value: formatReading(latestValues.value.spindleTempC), unit: '°C', buffer: stream.temperatureBuffer.value },
  { key: 'power', label: t('machines.live.power'), value: formatReading(latestValues.value.powerKw, 2), unit: 'kW', buffer: stream.powerBuffer.value },
  { key: 'rpm', label: t('machines.live.spindleSpeed'), value: formatReading(latestValues.value.spindleRpm, 0), unit: 'rpm', buffer: stream.spindleRpmBuffer.value },
  { key: 'cycleMs', label: t('machines.live.lastCycle'), value: formatReading(latestValues.value.cycleTimeMs != null ? latestValues.value.cycleTimeMs / 1000 : null, 2), unit: 's', buffer: stream.cycleTimeBuffer.value },
  { key: 'frequency', label: t('machines.live.mainsFrequency'), value: formatReading(latestValues.value.frequencyHz, 2), unit: 'Hz', buffer: stream.frequencyBuffer.value }
])
</script>

<template>
  <PageSection :title="t('machines.live.title')" data-testid="station-live">
    <template #actions>
      <StatusBadge :tone="state.tone" :label="state.label" data-testid="station-live-state" />
      <StatusBadge :tone="signal.tone" :label="signal.label" plain />
      <NuxtLink :to="{ path: '/dashboard/telemetry', query: { station: stationId } }" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">{{ t('machines.live.hub') }}</NuxtLink>
    </template>

    <p v-if="kpiError && !hasAnything" class="text-sm text-muted-foreground">{{ kpiError }}</p>
    <p v-else-if="!hasAnything && kpiLoading" class="text-sm text-muted-foreground" role="status">{{ t('machines.live.loading') }}</p>
    <p v-else-if="!hasAnything" class="text-sm text-muted-foreground" data-testid="station-live-empty">
      {{ t('machines.live.empty') }}
    </p>

    <template v-else>
      <dl class="grid grid-cols-2 lg:grid-cols-4 gap-x-6 gap-y-4">
        <div v-for="f in production" :key="f.key" class="min-w-0">
          <dt class="text-xs text-muted-foreground">{{ f.label }}</dt>
          <dd class="mt-0.5">
            <span class="text-2xl font-semibold tabular-nums text-foreground">{{ f.value }}</span>
            <span v-if="f.unit" class="ml-1 text-sm text-muted-foreground">{{ f.unit }}</span>
            <span v-if="f.note" class="block text-xs text-muted-foreground tabular-nums">{{ f.note }}</span>
          </dd>
        </div>
      </dl>

      <div class="mt-5 pt-4 border-t border-border grid grid-cols-2 md:grid-cols-3 gap-x-6 gap-y-4">
        <div v-for="d in dynamics" :key="d.key" class="min-w-0">
          <div class="flex items-baseline justify-between gap-2">
            <span class="text-xs text-muted-foreground truncate">{{ d.label }}</span>
            <span class="text-sm font-medium tabular-nums whitespace-nowrap">{{ d.value }} <span class="text-xs font-normal text-muted-foreground">{{ d.unit }}</span></span>
          </div>
          <Sparkline :buffer="d.buffer" :revision="sampleCount" :height="36" :stale="stale" :label="t('machines.live.trend', { label: d.label })" />
        </div>
      </div>
      <p class="mt-3 text-xs text-muted-foreground">{{ t('machines.live.trendsNote') }}</p>
    </template>
  </PageSection>
</template>
