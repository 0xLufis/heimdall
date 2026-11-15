<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import type { DashboardTrendDay } from '~/types/dashboard'

/**
 * Tickets opened vs resolved per day (grouped bars). Colours are categorical slots 1 / 2 of the dataviz
 * reference palette, validated on this app's card surfaces (#ffffff light, #15181e dark). Identity is
 * never colour alone: legend, per-day tooltip and a table for screen readers.
 */
const props = defineProps<{ days: DashboardTrendDay[] }>()

// The SVG is drawn at its container's pixel width (ResizeObserver), so text and marks keep their real size
// at any width instead of scaling with a fixed viewBox.
const root = ref<HTMLElement | null>(null)
const measured = ref(640)
const WIDTH = computed(() => Math.max(240, measured.value))
const HEIGHT = 170
const PAD_TOP = 12
const PAD_BOTTOM = 24
const PAD_LEFT = 32
let observer: ResizeObserver | null = null
onMounted(() => {
  if (!root.value) return
  measured.value = root.value.clientWidth || measured.value
  observer = new ResizeObserver(entries => {
    const w = entries[0]?.contentRect.width
    if (w) measured.value = w
  })
  observer.observe(root.value)
})
onUnmounted(() => observer?.disconnect())
const BAR_GAP = 2

const plotHeight = HEIGHT - PAD_TOP - PAD_BOTTOM
const max = computed(() => Math.max(1, ...props.days.flatMap(d => [d.opened, d.resolved])))
/** A round top for the axis: 1, 2, 5 × 10^n. */
const axisMax = computed(() => {
  const m = max.value
  const p = 10 ** Math.floor(Math.log10(m))
  return [1, 2, 5, 10].map(s => s * p).find(v => v >= m) ?? m
})
const slot = computed(() => (WIDTH.value - PAD_LEFT) / Math.max(1, props.days.length))
const barWidth = computed(() => Math.min(22, (slot.value * 0.6 - BAR_GAP) / 2))

const y = (v: number) => PAD_TOP + plotHeight - (v / axisMax.value) * plotHeight
const barHeight = (v: number) => (v / axisMax.value) * plotHeight

/** Bar path: 4px rounded top, square on the baseline. */
function barPath(x: number, value: number, w: number): string {
  const h = barHeight(value)
  if (h <= 0) return ''
  const r = Math.min(4, h, w / 2)
  const top = y(value)
  const base = PAD_TOP + plotHeight
  return `M${x},${base} V${top + r} Q${x},${top} ${x + r},${top} H${x + w - r} Q${x + w},${top} ${x + w},${top + r} V${base} Z`
}

const groups = computed(() => props.days.map((d, i) => {
  const center = PAD_LEFT + slot.value * i + slot.value / 2
  const left = center - barWidth.value - BAR_GAP / 2
  return { ...d, i, center, openedX: left, resolvedX: center + BAR_GAP / 2, label: dayLabel(d.date) }
}))

function dayLabel(date: string): string {
  const d = new Date(date + 'T00:00:00Z')
  return d.toLocaleDateString(undefined, { weekday: 'short', timeZone: 'UTC' })
}
function fullDate(date: string): string {
  return new Date(date + 'T00:00:00Z').toLocaleDateString(undefined, { weekday: 'long', month: 'short', day: 'numeric', timeZone: 'UTC' })
}

const hovered = ref<number | null>(null)
const tooltip = computed(() => hovered.value === null ? null : groups.value[hovered.value] ?? null)
const tooltipLeftPct = computed(() => tooltip.value ? Math.min(78, Math.max(4, (tooltip.value.center / WIDTH.value) * 100 - 10)) : 0)
</script>

<template>
  <div ref="root" class="trend-chart relative">
    <div class="flex items-center gap-4 text-[11px] text-muted-foreground mb-2" aria-hidden="true">
      <span class="flex items-center gap-1.5"><span class="w-2.5 h-2.5 rounded-sm swatch-opened" />Opened</span>
      <span class="flex items-center gap-1.5"><span class="w-2.5 h-2.5 rounded-sm swatch-resolved" />Resolved</span>
    </div>

    <svg :viewBox="`0 0 ${WIDTH} ${HEIGHT}`" class="w-full h-auto block" role="img" aria-label="Tickets opened and resolved per day, last 7 days" @mouseleave="hovered = null">
      <!-- Recessive grid: baseline, middle and top with their values. -->
      <g class="text-border">
        <template v-for="f in [0, 0.5, 1]" :key="f">
          <line :x1="PAD_LEFT" :x2="WIDTH" :y1="y(axisMax * f)" :y2="y(axisMax * f)" stroke="currentColor" :stroke-dasharray="f === 0 ? undefined : '2 3'" stroke-width="1" />
          <text :x="PAD_LEFT - 6" :y="y(axisMax * f) + 3" text-anchor="end" class="fill-muted-foreground" font-size="11">{{ Math.round(axisMax * f) }}</text>
        </template>
      </g>

      <g v-for="g in groups" :key="g.date">
        <rect
          :x="g.center - slot / 2" :y="PAD_TOP" :width="slot" :height="plotHeight + PAD_BOTTOM"
          :class="hovered === g.i ? 'fill-muted/50' : 'fill-transparent'"
          @mouseenter="hovered = g.i"
        />
        <path :d="barPath(g.openedX, g.opened, barWidth)" class="bar-opened" pointer-events="none" />
        <path :d="barPath(g.resolvedX, g.resolved, barWidth)" class="bar-resolved" pointer-events="none" />
        <text :x="g.center" :y="HEIGHT - 6" text-anchor="middle" font-size="11" class="fill-muted-foreground" pointer-events="none">{{ g.label }}</text>
      </g>
    </svg>

    <div
      v-if="tooltip"
      class="absolute top-6 pointer-events-none rounded-md border border-border bg-popover text-popover-foreground shadow-md px-2.5 py-1.5 text-[11px] min-w-[130px]"
      :style="{ left: tooltipLeftPct + '%' }"
    >
      <div class="font-medium mb-1">{{ fullDate(tooltip.date) }}</div>
      <div class="flex items-center justify-between gap-3"><span class="flex items-center gap-1.5"><span class="w-2 h-2 rounded-sm swatch-opened" />Opened</span><span class="font-mono">{{ tooltip.opened }}</span></div>
      <div class="flex items-center justify-between gap-3"><span class="flex items-center gap-1.5"><span class="w-2 h-2 rounded-sm swatch-resolved" />Resolved</span><span class="font-mono">{{ tooltip.resolved }}</span></div>
    </div>

    <table class="sr-only">
      <caption>Tickets opened and resolved per day</caption>
      <thead><tr><th scope="col">Day</th><th scope="col">Opened</th><th scope="col">Resolved</th></tr></thead>
      <tbody>
        <tr v-for="d in days" :key="d.date"><th scope="row">{{ fullDate(d.date) }}</th><td>{{ d.opened }}</td><td>{{ d.resolved }}</td></tr>
      </tbody>
    </table>
  </div>
</template>

<style>
.trend-chart {
  --series-opened: #2a78d6;
  --series-resolved: #eb6834;
}
.dark .trend-chart {
  --series-opened: #3987e5;
  --series-resolved: #d95926;
}
.bar-opened { fill: var(--series-opened); }
.bar-resolved { fill: var(--series-resolved); }
.swatch-opened { background: var(--series-opened); }
.swatch-resolved { background: var(--series-resolved); }
</style>
