<script setup lang="ts">
import { formatTime } from '~/utils/dateFormat'
import { computed, useId } from 'vue'
import { CheckCircle2, X, Plus, ArrowUpRight, Clock, Cpu, Radio } from 'lucide-vue-next'
import { useStationTelemetry, type StationTelemetryKpi, type StationSlaSummary, type StationOscillationData } from '~/composables/useStationTelemetry'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
// i18n-allow: OEE, RPM, mm, kW
const { t, tEnum } = useAppI18n()

const props = withDefaults(
  defineProps<{
    handle: string
    name?: string
    /** null / undefined: no telemetry has been reported for this station yet. */
    kpi?: StationTelemetryKpi | null
    sla?: StationSlaSummary
    /** The station page of the pin's machine ("Open station"); null when the pin has no registered machine. */
    stationPath?: string | null
    oscillation?: StationOscillationData | null
    showYield?: boolean
    showPartsHour?: boolean
    showOee?: boolean
    showSla?: boolean
    showOscillation?: boolean
    isFlippedBottom?: boolean
    /** Hard size limits from the parent's viewport-clamping so the DOM box never exceeds the computed one. */
    maxWidthPx?: number
    maxHeightPx?: number
    /** Horizontal position of the pointer arrow (anchor) relative to the card's left edge. */
    arrowOffsetPx?: number
  }>(),
  {
    name: '',
    kpi: null,
    oscillation: null,
    showYield: true,
    showPartsHour: true,
    showOee: true,
    showSla: true,
    showOscillation: true,
    isFlippedBottom: false
  }
)

const emit = defineEmits<{
  (e: 'toggle-expand'): void
  (e: 'select-station', handle: string): void
  (e: 'create-ticket', handle: string): void
  (e: 'view-ticket', ticketId: string): void
}>()

const { getStationOscillation } = useStationTelemetry()

const activeOscillation = computed<StationOscillationData | null>(() => {
  return props.oscillation ?? getStationOscillation(props.handle)
})

// SVG ids are document-global: derive a unique, attribute-safe id per instance.
const gradientId = `station-spark-${useId() ?? ''}-${(props.handle || '').replace(/[^A-Za-z0-9_-]/g, '_')}`

const lastSampleText = computed(() => {
  const ts = activeOscillation.value?.timestamp
  if (!ts || !Number.isFinite(ts)) return null
  return formatTime(ts, true)
})

const partsRatePct = computed(() => {
  const k = props.kpi
  if (!k || k.partsPerHour === null || k.targetPartsPerHour === null || !(k.targetPartsPerHour > 0)) return 0
  return Math.max(0, Math.min(100, (k.partsPerHour / k.targetPartsPerHour) * 100))
})

/** Formats a reported value; '—' when the PLC has not reported it. */
const fmt = (v: number | null | undefined, digits?: number) =>
  typeof v === 'number' && Number.isFinite(v) ? (digits === undefined ? String(v) : v.toFixed(digits)) : '—'

const pct = (v: number | null | undefined) => Math.max(0, Math.min(100, Number.isFinite(v) ? (v as number) : 0))

const cardStyle = computed(() => {
  const style: Record<string, string> = {}
  if (props.maxWidthPx && props.maxWidthPx > 0) {
    style.width = `${Math.min(320, props.maxWidthPx)}px`
    style.maxWidth = `${props.maxWidthPx}px`
  }
  if (props.maxHeightPx && props.maxHeightPx > 0) style.maxHeight = `${props.maxHeightPx}px`
  return style
})

const arrowStyle = computed(() => {
  if (props.arrowOffsetPx === undefined) return {}
  // Arrow is a 12px rotated square: center it on the anchor.
  return { left: `${Math.max(6, props.arrowOffsetPx - 6)}px` }
})

const sparklinePoints = computed(() => {
  const history = activeOscillation.value?.history || []
  if (history.length <= 1) return '0,15 100,15'

  const min = Math.min(...history, 0.4)
  const max = Math.max(...history, 3.2)
  const range = max - min || 1.0

  return history
    .map((val, idx) => {
      const x = (idx / (history.length - 1)) * 100
      const y = 26 - ((val - min) / range) * 22
      return `${x.toFixed(1)},${y.toFixed(1)}`
    })
    .join(' ')
})

const sparklineAreaPoints = computed(() => {
  const pts = sparklinePoints.value
  if (!pts) return '0,28 100,28'
  return `0,28 ${pts} 100,28`
})

const latestPoint = computed(() => {
  const history = activeOscillation.value?.history || []
  const lastVal = history[history.length - 1]
  if (lastVal === undefined) return { x: 100, y: 14 }
  const min = Math.min(...history, 0.4)
  const max = Math.max(...history, 3.2)
  const range = max - min || 1.0
  const y = 26 - ((lastVal - min) / range) * 22
  return { x: 100, y: Number(y.toFixed(1)) }
})

const oeeColorClass = computed(() => {
  const val = props.kpi?.oee
  if (val === undefined || val === null) return 'text-slate-400 bg-slate-500/10 border-slate-500/30'
  if (val >= 85) return 'text-emerald-400 bg-emerald-500/10 border-emerald-500/30'
  if (val >= 70) return 'text-amber-400 bg-amber-500/10 border-amber-500/30'
  return 'text-rose-400 bg-rose-500/10 border-rose-500/30'
})

const oeeBarColor = computed(() => {
  const val = props.kpi?.oee ?? 0
  if (val >= 85) return 'bg-emerald-500'
  if (val >= 70) return 'bg-amber-500'
  return 'bg-rose-500'
})

const slaBadgeClass = computed(() => {
  if (!props.sla || props.sla.slaHealth === 'none') {
    return 'text-emerald-400 bg-emerald-500/10 border-emerald-500/30'
  }
  if (props.sla.slaHealth === 'breached') {
    return 'text-rose-400 bg-rose-500/20 border-rose-500/50'
  }
  if (props.sla.slaHealth === 'warning') {
    return 'text-amber-400 bg-amber-500/20 border-amber-500/40'
  }
  return 'text-sky-400 bg-sky-500/10 border-sky-500/30'
})

const statusBadgeClass = computed(() => {
  switch (props.kpi?.operationalStatus) {
    case 'RUNNING':
      return 'bg-emerald-500/15 text-emerald-400 border-emerald-500/30'
    case 'IDLE':
      return 'bg-amber-500/15 text-amber-400 border-amber-500/30'
    case 'WARNING':
      return 'bg-orange-500/15 text-orange-400 border-orange-500/30'
    case 'FAULTED':
      return 'bg-rose-500/20 text-rose-400 border-rose-500/40'
    case 'MAINTENANCE':
      return 'bg-muted text-muted-foreground border-border'
    default:
      return 'bg-slate-500/15 text-slate-400 border-slate-500/30'
  }
})
</script>

<template>
  <div class="station-telemetry-bubble font-sans select-none pointer-events-auto">
    <!-- Station card (the map shows a colour-coded pin until it is opened) -->
    <div
      @click.stop
      :style="cardStyle"
      class="expanded-card relative w-72 sm:w-80 max-h-[min(500px,calc(100vh-140px))] overflow-y-auto custom-scrollbar bg-slate-950/95 border border-slate-700 rounded-lg p-3 text-slate-100 flex flex-col gap-2.5 animate-in fade-in zoom-in-95 duration-150"
    >
      <!-- Pointer Connector Indicator -->
      <div
        v-if="isFlippedBottom"
        :style="arrowStyle"
        class="absolute -top-1.5 left-6 w-3 h-3 bg-slate-950 border-t border-l border-slate-700 transform rotate-45 pointer-events-none"
      />
      <div
        v-else
        :style="arrowStyle"
        class="absolute -bottom-1.5 left-6 w-3 h-3 bg-slate-950 border-b border-r border-slate-700 transform rotate-45 pointer-events-none"
      />
      <!-- Card Header -->
      <div class="flex items-center justify-between pb-2 border-b border-slate-800">
        <div class="flex items-center gap-2">
          <div class="p-1 rounded bg-indigo-500/10 border border-indigo-500/20 text-indigo-400">
            <Cpu class="size-3.5" />
          </div>
          <div>
            <div class="flex items-center gap-1.5">
              <span class="text-xs font-bold text-white font-mono">{{ handle }}</span>
              <span :class="statusBadgeClass" class="text-2xs px-1.5 py-0.2 rounded font-semibold border">
                {{ kpi ? tEnum('kiosk.telemetry.state', kpi.operationalStatus) : t('map.bubble.noData') }}
              </span>
            </div>
            <p class="text-2xs text-slate-400 truncate max-w-[170px]" :title="kpi?.name || name || handle">
              {{ kpi?.name || name || handle }}
            </p>
          </div>
        </div>

        <button
          @click.stop="emit('toggle-expand')"
          class="p-1 text-slate-400 hover:text-white hover:bg-slate-800 rounded transition-colors"
          :title="t('map.bubble.close')"
          :aria-label="t('map.bubble.close')"
        >
          <X class="size-3.5" />
        </button>
      </div>

      <!-- Key At-A-Glance Stats Grid (OEE, Yield, Parts/Hour) -->
      <div
        v-if="!kpi"
        class="no-telemetry p-2 bg-slate-900/80 rounded-lg border border-slate-800/80 text-2xs text-slate-400"
      >
        {{ t('map.bubble.noTelemetry') }}
      </div>
      <div v-else class="grid grid-cols-3 gap-2 p-2 bg-slate-900/80 rounded-lg border border-slate-800/80">
        <!-- OEE Metric Column -->
        <div class="flex flex-col">
          <span class="text-2xs font-semibold text-slate-400">OEE</span>
          <span class="text-sm font-semibold font-mono mt-0.5" :class="oeeColorClass.split(' ')[0]">
            {{ fmt(kpi.oee) }}%
          </span>
          <div class="w-full bg-slate-800 rounded-full h-1 mt-1 overflow-hidden">
            <div :class="oeeBarColor" class="h-full rounded-full motion-safe:transition-[width] duration-500" :style="{ width: `${pct(kpi.oee)}%` }"></div>
          </div>
          <span class="text-2xs text-slate-400 mt-1 font-mono">
            A:{{ fmt(kpi.availability) }}% P:{{ fmt(kpi.performance) }}%
          </span>
        </div>

        <!-- YIELD Metric Column -->
        <div class="flex flex-col border-l border-slate-800 pl-2">
          <span class="text-2xs font-semibold text-slate-400">{{ t('map.bubble.yield') }}</span>
          <span class="text-sm font-semibold font-mono text-cyan-400 mt-0.5">
            {{ fmt(kpi.yield) }}%
          </span>
          <div class="w-full bg-slate-800 rounded-full h-1 mt-1 overflow-hidden">
            <div class="bg-cyan-500 h-full rounded-full motion-safe:transition-[width] duration-500" :style="{ width: `${pct(kpi.yield)}%` }"></div>
          </div>
          <span class="text-2xs text-slate-400 mt-1 font-mono">
            {{ t('map.bubble.scrap', { count: fmt(kpi.scrapParts) }) }}
          </span>
        </div>

        <!-- PARTS/HOUR Metric Column -->
        <div class="flex flex-col border-l border-slate-800 pl-2">
          <span class="text-2xs font-semibold text-slate-400">{{ t('map.bubble.partsPerHour') }}</span>
          <span class="text-sm font-semibold font-mono text-indigo-400 mt-0.5">
            {{ fmt(kpi.partsPerHour) }}
          </span>
          <div class="w-full bg-slate-800 rounded-full h-1 mt-1 overflow-hidden">
            <div class="bg-indigo-500 h-full rounded-full motion-safe:transition-[width] duration-500" :style="{ width: `${partsRatePct}%` }"></div>
          </div>
          <span class="text-2xs text-slate-400 mt-1 font-mono">
            {{ t('map.bubble.tact', { seconds: fmt(kpi.cycleTimeSeconds) }) }}
          </span>
        </div>
      </div>

      <!-- Sub-Second Live Dynamics & Oscillation Waveform -->
      <div v-if="showOscillation && activeOscillation" class="p-2 bg-slate-900/85 rounded-lg border border-slate-800/90 flex flex-col gap-1.5">
        <div class="flex items-center justify-between">
          <div class="flex items-center gap-1.5">
            <Radio class="size-3 text-cyan-400" />
            <span class="text-2xs font-bold text-slate-300">{{ t('map.bubble.dynamics') }}</span>
          </div>

          <div
            v-if="lastSampleText"
            class="flex items-center gap-1 px-1.5 py-0.5 rounded bg-emerald-500/10 border border-emerald-500/30 text-2xs font-mono text-emerald-400 font-semibold"
            :title="t('map.bubble.lastSample')"
          >
            <span>{{ lastSampleText }}</span>
          </div>
        </div>

        <!-- Real-Time Sparkline Waveform -->
        <div class="relative w-full h-9 bg-slate-950/80 rounded border border-slate-800 overflow-hidden flex items-center px-1">
          <svg class="w-full h-7 overflow-visible" viewBox="0 0 100 28" preserveAspectRatio="none">
            <defs>
              <linearGradient :id="gradientId" x1="0%" y1="0%" x2="0%" y2="100%">
                <stop offset="0%" stop-color="#06b6d4" stop-opacity="0.45" />
                <stop offset="100%" stop-color="#06b6d4" stop-opacity="0.0" />
              </linearGradient>
            </defs>
            <polygon :points="sparklineAreaPoints" :fill="`url(#${gradientId})`" />
            <polyline :points="sparklinePoints" fill="none" stroke="#22d3ee" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />
            <circle :cx="latestPoint.x" :cy="latestPoint.y" r="2.5" fill="#38bdf8" />
          </svg>
        </div>

        <!-- Dynamic Metrics Grid -->
        <div class="grid grid-cols-3 gap-1.5 text-center">
          <div class="bg-slate-950/70 p-1 rounded border border-slate-800/70">
            <div class="text-2xs text-slate-400 font-medium">{{ t('map.bubble.vibration') }}</div>
            <div class="text-2xs font-mono font-bold text-cyan-300">
              {{ fmt(activeOscillation.vibrationMmS, 2) }} <span class="text-2xs font-normal text-slate-400">mm/s</span>
            </div>
          </div>
          <div class="bg-slate-950/70 p-1 rounded border border-slate-800/70">
            <div class="text-2xs text-slate-400 font-medium">{{ t('map.bubble.spindle') }}</div>
            <div class="text-2xs font-mono font-bold text-indigo-300">
              {{ fmt(activeOscillation.spindleRpm, 0) }} <span class="text-2xs font-normal text-slate-400">RPM</span>
            </div>
          </div>
          <div class="bg-slate-950/70 p-1 rounded border border-slate-800/70">
            <div class="text-2xs text-slate-400 font-medium">{{ t('map.bubble.power') }}</div>
            <div class="text-2xs font-mono font-bold text-amber-300">
              {{ fmt(activeOscillation.powerKw, 1) }} <span class="text-2xs font-normal text-slate-400">kW</span>
            </div>
          </div>
        </div>
      </div>

      <!-- SLA Tickets Overlay Section -->
      <div class="p-2 bg-slate-900/60 rounded-lg border border-slate-800/80 flex flex-col gap-1.5">
        <div class="flex items-center justify-between">
          <div class="flex items-center gap-1.5">
            <Clock class="size-3 text-slate-400" />
            <span class="text-2xs font-bold text-slate-300">{{ t('map.bubble.slaTickets') }}</span>
          </div>

          <span
            :class="slaBadgeClass"
            class="text-2xs px-1.5 py-0.2 rounded font-mono font-bold border"
          >
            {{ sla?.earliestDueText || (sla?.openTickets ? t('map.sla.active', { count: sla.openTickets }) : t('map.sla.compliant')) }}
          </span>
        </div>

        <!-- Active Tickets List -->
        <div v-if="sla && sla.tickets && sla.tickets.length > 0" class="flex flex-col gap-1 max-h-24 overflow-y-auto pr-1">
          <div
            v-for="ticket in sla.tickets.slice(0, 3)"
            :key="ticket.id"
            @click="emit('view-ticket', ticket.id)"
            class="p-1.5 rounded bg-slate-950 hover:bg-slate-800 border border-slate-800/90 cursor-pointer flex items-center justify-between text-2xs transition-colors group"
          >
            <div class="flex items-center gap-1.5 truncate mr-2">
              <span
                :class="{
                  'bg-rose-500/20 text-rose-400 border-rose-500/40': ticket.priority === 'Critical',
                  'bg-orange-500/20 text-orange-400 border-orange-500/40': ticket.priority === 'High',
                  'bg-amber-500/20 text-amber-400 border-amber-500/40': ticket.priority === 'Medium',
                  'bg-slate-500/20 text-slate-400 border-slate-500/40': ticket.priority === 'Low'
                }"
                class="text-2xs font-mono px-1 py-0.2 rounded border font-bold shrink-0"
              >
                {{ tEnum('tickets.priority', ticket.priority) }}
              </span>
              <span class="truncate text-slate-200 group-hover:text-indigo-300 transition-colors">
                {{ ticket.title }}
              </span>
            </div>

            <ArrowUpRight class="size-2.5 text-slate-500 group-hover:text-indigo-400 shrink-0" />
          </div>
        </div>

        <div v-else class="text-2xs text-slate-400 py-1 flex items-center gap-1.5">
          <CheckCircle2 class="size-3 text-emerald-400 shrink-0" />
          <span>{{ t('map.bubble.noTickets') }}</span>
        </div>
      </div>

      <!-- Action Footer -->
      <div class="flex items-center justify-between gap-2 pt-1">
        <NuxtLink
          v-if="stationPath"
          :to="stationPath"
          class="flex-1 py-1 px-2 rounded bg-slate-900 hover:bg-slate-800 border border-slate-800 text-2xs font-semibold text-slate-200 transition-colors text-center"
          data-testid="bubble-open-station"
        >
          {{ t('map.bubble.openStation') }}
        </NuxtLink>
        <button
          type="button"
          @click="emit('select-station', handle)"
          class="py-1 px-2 rounded bg-slate-900 hover:bg-slate-800 border border-slate-800 text-2xs font-semibold text-slate-200 transition-colors text-center"
          :class="stationPath ? '' : 'flex-1'"
          :title="t('map.bubble.showInListTitle')"
        >
          {{ t('map.bubble.showInList') }}
        </button>

        <button
          type="button"
          @click="emit('create-ticket', handle)"
          class="py-1 px-2 rounded bg-indigo-600 hover:bg-indigo-500 text-white text-2xs font-semibold flex items-center gap-1 transition-colors"
        >
          <Plus class="size-2.5" />
          <span>{{ t('map.bubble.ticket') }}</span>
        </button>
      </div>
    </div>
  </div>
</template>

<style scoped>
.station-telemetry-bubble {
  display: inline-block;
  will-change: transform;
}
</style>
