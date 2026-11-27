<script setup lang="ts">
/**
 * One live figure of one station inside a list row (state, OEE, parts per hour, last sample).
 * A component of its own so that a station's telemetry update re-renders this cell only, not the
 * table around it (the simulator sends ~60 hub messages a second).
 *
 * Props: machine (id / pinnedObjectHandle / customIdentifier are tried in that order), field, now.
 */
import { computed } from 'vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import { useStationTelemetry, type StationTelemetryKpi } from '~/composables/useStationTelemetry'
import { formatReading, operationalState } from '~/utils/stationStatus'
import { relativeTimeLabel } from '~/utils/dateFormat'
import { useAppI18n } from '~/composables/useAppI18n'

const props = withDefaults(defineProps<{
  machine: { id?: string | null; pinnedObjectHandle?: string | null; customIdentifier?: string | null }
  field: 'state' | 'oee' | 'partsPerHour' | 'tickets' | 'lastSample'
  now?: number
}>(), { now: () => Date.now() })

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const { getStationKpi } = useStationTelemetry()

const kpi = computed<StationTelemetryKpi | null>(() => {
  const m = props.machine
  return (m?.id && getStationKpi(String(m.id)))
    || (m?.pinnedObjectHandle && getStationKpi(m.pinnedObjectHandle))
    || (m?.customIdentifier && getStationKpi(m.customIdentifier))
    || null
})
const state = computed(() => operationalState(kpi.value?.operationalStatus))
</script>

<template>
  <StatusBadge v-if="field === 'state'" plain :tone="state.tone" :label="state.label" />
  <span v-else-if="field === 'oee'" class="tabular-nums whitespace-nowrap">{{ formatReading(kpi?.oee) }}<span v-if="kpi?.oee != null" class="text-muted-foreground">&nbsp;%</span></span>
  <span v-else-if="field === 'partsPerHour'" class="tabular-nums whitespace-nowrap">
    {{ formatReading(kpi?.partsPerHour, 0) }}<span v-if="kpi?.targetPartsPerHour != null" class="text-muted-foreground"> / {{ formatReading(kpi.targetPartsPerHour, 0) }}</span>
  </span>
  <span v-else-if="field === 'tickets'" class="tabular-nums" :class="kpi?.criticalTicketCount ? 'text-rose-700 dark:text-rose-300 font-medium' : kpi?.activeTicketCount ? 'text-foreground' : 'text-muted-foreground'">
    {{ kpi ? kpi.activeTicketCount : '—' }}<span v-if="kpi?.criticalTicketCount" class="ml-1 text-xs font-normal">{{ t('machines.table.critical', { count: kpi.criticalTicketCount }) }}</span>
  </span>
  <span v-else class="text-muted-foreground whitespace-nowrap">{{ kpi?.lastTelemetryAt ? relativeTimeLabel(kpi.lastTelemetryAt, now) : '—' }}</span>
</template>
