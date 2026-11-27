<script setup lang="ts">
/**
 * The station's last reported production figures in one row (OEE, parts per hour, vibration,
 * temperature) from the shared station KPI store. Used by the station quick view; the station page
 * has the full live panel (`StationLivePanel.vue`).
 *
 * Props: stationKey (machine id or identifier).
 */
import { computed, ref } from 'vue'
import { useIntervalFn } from '@vueuse/core'
import PageSection from '~/components/common/PageSection.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import { useStationTelemetry } from '~/composables/useStationTelemetry'
import { formatReading, operationalState } from '~/utils/stationStatus'
import { relativeTimeLabel } from '~/utils/dateFormat'
import { useAppI18n } from '~/composables/useAppI18n'

const props = defineProps<{ stationKey: string }>()

// i18n: every user-visible text goes through t()
// i18n-allow: mm, OEE
const { t } = useAppI18n()

const { getStationKpi, getStationOscillation } = useStationTelemetry()
const kpi = computed(() => (props.stationKey ? getStationKpi(props.stationKey) : null))
const oscillation = computed(() => (props.stationKey ? getStationOscillation(props.stationKey) : null))
const state = computed(() => operationalState(kpi.value?.operationalStatus))

const now = ref(Date.now())
useIntervalFn(() => { now.value = Date.now() }, 15_000)
</script>

<template>
  <PageSection :title="t('machines.summary.title')" data-testid="station-telemetry-summary">
    <template #actions>
      <StatusBadge v-if="kpi" :tone="state.tone" :label="state.label" />
      <NuxtLink v-if="stationKey" :to="{ path: '/dashboard/telemetry', query: { station: stationKey } }" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">{{ t('machines.summary.openLive') }}</NuxtLink>
    </template>
    <dl v-if="kpi?.lastTelemetryAt || oscillation" class="grid grid-cols-2 sm:grid-cols-4 gap-x-6 gap-y-3">
      <div>
        <dt class="text-xs text-muted-foreground">OEE</dt>
        <dd class="text-base font-semibold tabular-nums">{{ formatReading(kpi?.oee) }} <span class="text-xs font-normal text-muted-foreground">%</span></dd>
      </div>
      <div>
        <dt class="text-xs text-muted-foreground">{{ t('machines.summary.partsPerHour') }}</dt>
        <dd class="text-base font-semibold tabular-nums">
          {{ formatReading(kpi?.partsPerHour, 0) }}
          <span v-if="kpi?.targetPartsPerHour != null" class="text-xs font-normal text-muted-foreground">{{ t('machines.summary.of', { value: formatReading(kpi.targetPartsPerHour, 0) }) }}</span>
        </dd>
      </div>
      <div>
        <dt class="text-xs text-muted-foreground">{{ t('machines.summary.vibration') }}</dt>
        <dd class="text-base font-semibold tabular-nums">{{ formatReading(oscillation?.vibrationMmS, 2) }} <span class="text-xs font-normal text-muted-foreground">mm/s</span></dd>
      </div>
      <div>
        <dt class="text-xs text-muted-foreground">{{ t('machines.summary.temperature') }}</dt>
        <dd class="text-base font-semibold tabular-nums">{{ formatReading(oscillation?.temperatureC) }} <span class="text-xs font-normal text-muted-foreground">°C</span></dd>
      </div>
    </dl>
    <p v-else class="text-sm text-muted-foreground">{{ t('machines.summary.empty') }}</p>
    <p v-if="kpi?.lastTelemetryAt" class="text-xs text-muted-foreground mt-3">{{ t('machines.summary.lastSample', { time: relativeTimeLabel(kpi.lastTelemetryAt, now) }) }}</p>
  </PageSection>
</template>
