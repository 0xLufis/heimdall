<script setup lang="ts">
/**
 * The overview's pinned station measurements with their current values. Mounted only while something is pinned:
 * it is what subscribes the overview to the station telemetry (snapshot plus live samples, `useStationTelemetry`).
 */
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { X } from 'lucide-vue-next'
import { useStationTelemetry } from '~/composables/useStationTelemetry'
import { formatPinnedValue, pinnedReading } from '~/utils/pinnedTelemetry'
import { relativeTimeLabel } from '~/utils/dateFormat'
import type { PinnedTelemetryWidget } from '~/types/telemetryMetrics'

const props = defineProps<{ pins: PinnedTelemetryWidget[] }>()
const emit = defineEmits<{ unpin: [id: string] }>()

const { getStationKpi, getStationOscillation, stationKpis, stationOscillations } = useStationTelemetry()

const now = ref(Date.now())
let clock: ReturnType<typeof setInterval> | null = null
onMounted(() => { clock = setInterval(() => { now.value = Date.now() }, 15_000) })
onUnmounted(() => { if (clock) clearInterval(clock) })

const tiles = computed(() => {
  // Read the stores so the tiles follow new snapshots and samples.
  void stationKpis.value
  void stationOscillations.value
  return props.pins.map((pin) => {
    const reading = pinnedReading(pin.metricKey, getStationKpi(pin.machineId), getStationOscillation(pin.machineId))
    const at = reading.at !== null ? new Date(reading.at).toISOString() : null
    return {
      pin,
      value: formatPinnedValue(pin.metricKey, reading.value),
      hasValue: reading.value !== null,
      when: reading.source === 'none' ? 'The station has not reported telemetry.' : (at ? `reported ${relativeTimeLabel(at, now.value)}` : 'time unknown')
    }
  })
})
</script>

<template>
  <div class="grid grid-cols-2 lg:grid-cols-4 gap-3">
    <div v-for="t in tiles" :key="t.pin.id" class="relative rounded-lg border border-border bg-card px-4 py-3" data-testid="pinned-tile">
      <NuxtLink :to="{ path: '/dashboard/telemetry', query: { tab: 'live', station: t.pin.machineId } }" class="block text-2xs font-mono text-muted-foreground truncate pr-6 hover:text-foreground">{{ t.pin.machineName }}</NuxtLink>
      <div class="text-xs font-semibold text-foreground truncate pr-6">{{ t.pin.metricName }}</div>
      <div class="text-xl font-bold mt-1 tabular-nums" :class="t.hasValue ? 'text-foreground' : 'text-muted-foreground/70'" data-testid="pinned-value">
        {{ t.value }} <span v-if="t.hasValue" class="text-2xs font-normal text-muted-foreground">{{ t.pin.unit }}</span>
      </div>
      <div class="text-2xs text-muted-foreground" data-testid="pinned-as-of">{{ t.when }}</div>
      <button
        type="button"
        class="absolute top-2 right-2 p-1 text-muted-foreground hover:text-rose-500 rounded cursor-pointer"
        :title="`Unpin ${t.pin.metricName} of ${t.pin.machineName}`"
        :aria-label="`Unpin ${t.pin.metricName} of ${t.pin.machineName}`"
        data-testid="pinned-unpin"
        @click="emit('unpin', t.pin.id)"
      >
        <X class="w-3 h-3" />
      </button>
    </div>
  </div>
</template>
