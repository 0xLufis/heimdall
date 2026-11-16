<script setup lang="ts">
import { computed, ref } from 'vue'
import type { CircularBuffer } from '~/utils/CircularBuffer'
import { useElementWidth } from '~/composables/useElementWidth'
import { formatTimeSpan, medianInterval, scaleLinear, sparklineDomain, splitAtGaps } from '~/utils/chartScale'

/**
 * Trend of the buffered samples of one live signal, without axes: the card around it prints the
 * current value and min / avg / max.
 *
 * - x is the time each sample arrived, so a pause in the stream is a hole in the line, not a
 *   straight segment between two evenly spaced points.
 * - y spans the data, but at least 2 % of the level (see `sparklineDomain`).
 * - Fewer than two samples draw only the baseline: an empty trend looks empty.
 *
 * The ring buffer is mutated in place; `revision` (any number that changes with every sample)
 * tells the component to read it again.
 */
const props = withDefaults(defineProps<{
  buffer: CircularBuffer
  revision?: number
  height?: number
  /** Drawn as a dashed line when it lies inside the plotted range (a target or limit). */
  reference?: number | null
  /** The stream stopped: the line is dimmed. */
  stale?: boolean
  label?: string
}>(), { revision: 0, height: 40, reference: null, stale: false, label: 'Trend' })

const root = ref<HTMLElement | null>(null)
const width = useElementWidth(root, 240)
const PAD = 4

const geometry = computed(() => {
  void props.revision
  void props.buffer.version
  const values = props.buffer.toArray()
  const times = Array.from(props.buffer.timesArray())
  const count = values.length
  if (count < 2) return { count, path: '', end: null, referenceY: null, span: 0 }

  let min = Infinity
  let max = -Infinity
  for (let i = 0; i < count; i++) {
    const v = values[i]!
    if (v < min) min = v
    if (v > max) max = v
  }
  const [lo, hi] = sparklineDomain(min, max)
  const first = times[0]!
  const last = times[count - 1]!
  const timed = last > first
  const x = timed
    ? scaleLinear(first, last, PAD, width.value - PAD)
    : scaleLinear(0, count - 1, PAD, width.value - PAD)
  const y = scaleLinear(lo, hi, props.height - PAD, PAD)
  const at = (i: number) => (timed ? times[i]! : i)

  // A pause of more than three sample intervals is not bridged.
  const interval = timed ? medianInterval(times) : null
  const runs = timed && interval ? splitAtGaps(times, Math.max(interval * 3, 1500)) : [[0, count - 1] as [number, number]]
  let path = ''
  for (const [start, end] of runs) {
    for (let i = start; i <= end; i++) {
      path += `${i === start ? 'M' : 'L'}${Math.round(x(at(i)) * 10) / 10} ${Math.round(y(values[i]!) * 10) / 10}`
    }
    // A run of one sample would be invisible as a path: give it a visible length of zero with round caps.
    if (start === end) path += 'h0.01'
  }
  const reference = props.reference
  return {
    count,
    path,
    end: { x: x(at(count - 1)), y: y(values[count - 1]!) },
    referenceY: typeof reference === 'number' && reference >= lo && reference <= hi ? y(reference) : null,
    span: timed ? last - first : 0
  }
})

const ariaLabel = computed(() => geometry.value.count < 2
  ? `${props.label}: not enough samples for a trend yet`
  : `${props.label}: trend of the last ${geometry.value.count} samples${geometry.value.span ? ` over ${formatTimeSpan(geometry.value.span)}` : ''}`)
</script>

<template>
  <div ref="root" class="w-full" :style="{ height: `${height}px` }">
    <svg :viewBox="`0 0 ${width} ${height}`" :width="width" :height="height" class="block" role="img" :aria-label="ariaLabel" data-testid="sparkline">
      <line :x1="PAD" :x2="width - PAD" :y1="height - 0.5" :y2="height - 0.5" stroke="var(--viz-grid)" stroke-width="1" />
      <g v-if="geometry.path" :opacity="stale ? 0.4 : 1">
        <line
          v-if="geometry.referenceY !== null"
          :x1="PAD" :x2="width - PAD" :y1="geometry.referenceY" :y2="geometry.referenceY"
          class="stroke-muted-foreground" stroke-width="1" stroke-dasharray="3 3"
        />
        <path :d="geometry.path" fill="none" stroke="var(--viz-series-1)" stroke-width="1.75" stroke-linejoin="round" stroke-linecap="round" />
        <circle v-if="geometry.end" :cx="geometry.end.x" :cy="geometry.end.y" r="2.5" fill="var(--viz-series-1)" />
      </g>
    </svg>
  </div>
</template>
