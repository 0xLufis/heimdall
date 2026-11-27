<script setup lang="ts">
import { formatDayLabel } from '~/utils/dateFormat'
import { computed, ref } from 'vue'
import { useElementWidth } from '~/composables/useElementWidth'
import { countScale } from '~/utils/chartScale'
import type { DashboardTrendDay } from '~/types/dashboard'
import { timeZoneLabel } from '~/utils/timeZones'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * Tickets opened vs resolved per day (grouped bars). Colours are categorical slots 1 / 2 of the dataviz
 * reference palette (the app's `--viz-series-*` tokens), validated on the card surfaces (#ffffff light, #15181e dark). Identity is
 * never colour alone: legend, per-day tooltip and a table for screen readers.
 */
// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const props = withDefaults(defineProps<{
  days: DashboardTrendDay[]
  /** IANA zone whose calendar days the buckets are (the caller's organisation; UTC by default). */
  timeZone?: string | null
}>(), { timeZone: 'UTC' })

/** The zone the day buckets belong to, with its current offset: "Europe/Berlin (UTC+01:00)". */
const zoneLabel = computed(() => timeZoneLabel(props.timeZone))

// The SVG is drawn at its container's pixel width, so text and marks keep their real size
// at any width instead of scaling with a fixed viewBox.
const root = ref<HTMLElement | null>(null)
const measured = useElementWidth(root, 640)
const WIDTH = computed(() => Math.max(240, measured.value))
const HEIGHT = 170
const PAD_TOP = 12
const PAD_BOTTOM = 24
const PAD_LEFT = 32
const BAR_GAP = 2

const plotHeight = HEIGHT - PAD_TOP - PAD_BOTTOM
/** Counts start at zero and are whole numbers: whole-number ticks, never a repeated label. */
const axis = computed(() => countScale(Math.max(0, ...props.days.flatMap(d => [d.opened, d.resolved]))))
const axisMax = computed(() => axis.value.max)
const isEmpty = computed(() => props.days.every(d => d.opened === 0 && d.resolved === 0))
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
  return { ...d, i, center, openedX: left, resolvedX: center + BAR_GAP / 2, label: dayLabel(d.date), isLast: i === props.days.length - 1 }
}))

/**
 * Axis tick: the weekday of the bucket ("Fri", "P"); the table and tooltip carry the full `Fri 2026-11-20`. The
 * weekday is the label's first word: Hungarian abbreviations are one to three letters long.
 */
function dayLabel(date: string): string {
  return formatDayLabel(date).split(' ')[0] ?? ''
}
function fullDate(date: string): string {
  return formatDayLabel(date)
}

const hovered = ref<number | null>(null)
const tooltip = computed(() => hovered.value === null ? null : groups.value[hovered.value] ?? null)
const tooltipLeftPct = computed(() => tooltip.value ? Math.min(78, Math.max(4, (tooltip.value.center / WIDTH.value) * 100 - 10)) : 0)
</script>

<template>
  <div ref="root" class="trend-chart relative">
    <div class="flex items-center gap-4 text-2xs text-muted-foreground mb-2" aria-hidden="true">
      <span class="flex items-center gap-1.5"><span class="w-2.5 h-2.5 rounded-sm swatch-opened" />{{ t('dashboard.trend.opened') }}</span>
      <span class="flex items-center gap-1.5"><span class="w-2.5 h-2.5 rounded-sm swatch-resolved" />{{ t('dashboard.trend.resolved') }}</span>
      <span class="ml-auto" data-testid="trend-zone">{{ t('dashboard.trend.perDay', { zone: zoneLabel }) }}</span>
    </div>

    <svg :viewBox="`0 0 ${WIDTH} ${HEIGHT}`" class="w-full h-auto block" role="img" :aria-label="t('dashboard.trend.chartLabel', { zone: zoneLabel, count: days.length })" @mouseleave="hovered = null">
      <!-- Recessive grid: solid hairlines at whole-number ticks from zero. -->
      <g>
        <template v-for="tick in axis.ticks" :key="tick">
          <line :x1="PAD_LEFT" :x2="WIDTH" :y1="y(tick)" :y2="y(tick)" :stroke="tick === 0 ? 'var(--viz-axis)' : 'var(--viz-grid)'" stroke-width="1" />
          <text :x="PAD_LEFT - 6" :y="y(tick) + 4" text-anchor="end" class="fill-muted-foreground" font-size="11" style="font-variant-numeric: tabular-nums">{{ tick.toLocaleString('en-US') }}</text>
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
      class="absolute top-6 pointer-events-none rounded-md border border-border bg-popover text-popover-foreground px-2.5 py-1.5 text-2xs min-w-[130px]"
      :style="{ left: tooltipLeftPct + '%' }"
    >
      <div class="font-medium mb-1">{{ fullDate(tooltip.date) }}<span v-if="tooltip.isLast" class="font-normal text-muted-foreground"> · {{ t('dashboard.trend.soFar') }}</span></div>
      <div class="flex items-center justify-between gap-3"><span class="flex items-center gap-1.5"><span class="w-2 h-2 rounded-sm swatch-opened" />{{ t('dashboard.trend.opened') }}</span><span class="font-semibold tabular-nums">{{ tooltip.opened }}</span></div>
      <div class="flex items-center justify-between gap-3"><span class="flex items-center gap-1.5"><span class="w-2 h-2 rounded-sm swatch-resolved" />{{ t('dashboard.trend.resolved') }}</span><span class="font-semibold tabular-nums">{{ tooltip.resolved }}</span></div>
    </div>

    <p v-if="isEmpty" class="absolute inset-x-0 top-1/2 text-center text-xs text-muted-foreground pointer-events-none" data-testid="trend-empty">
      {{ t('dashboard.trend.empty') }}
    </p>

    <table class="sr-only">
      <caption>{{ t('dashboard.trend.caption') }}</caption>
      <thead><tr><th scope="col">{{ t('dashboard.trend.day') }}</th><th scope="col">{{ t('dashboard.trend.opened') }}</th><th scope="col">{{ t('dashboard.trend.resolved') }}</th></tr></thead>
      <tbody>
        <tr v-for="d in days" :key="d.date"><th scope="row">{{ fullDate(d.date) }}</th><td>{{ d.opened }}</td><td>{{ d.resolved }}</td></tr>
      </tbody>
    </table>
  </div>
</template>

<style>
.bar-opened { fill: var(--viz-series-1); }
.bar-resolved { fill: var(--viz-series-2); }
.swatch-opened { background: var(--viz-series-1); }
.swatch-resolved { background: var(--viz-series-2); }
</style>
