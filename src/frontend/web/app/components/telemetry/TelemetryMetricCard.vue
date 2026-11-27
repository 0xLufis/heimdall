<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { Component } from 'vue'
import { Card, CardContent } from '~/components/ui/card'
import Sparkline from '~/components/charts/Sparkline.vue'
import { AlertTriangle, Pin, PinOff } from 'lucide-vue-next'
import { formatTimeSpan } from '~/utils/chartScale'
import type { CircularBuffer } from '~/utils/CircularBuffer'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

/**
 * One live measurement: current value, trend, and min / avg / max of the buffered window.
 * A value that was never reported renders as an explicit "not reported" state, never as 0.
 */
const props = withDefaults(
  defineProps<{
    label: string
    unit: string
    value: number | null
    buffer: CircularBuffer
    icon?: Component
    digits?: number
    /** Changes with every received sample: the ring buffer is mutated in place and is not reactive. */
    revision?: number
    /** The stream stopped delivering samples: the trend is dimmed. */
    stale?: boolean
    /** Values at/above these are flagged; leave unset when no limit is known for the station. */
    warnAt?: number | null
    critAt?: number | null
    /** Reference the value is compared with (e.g. target cycle time), in the same unit. */
    target?: number | null
    /** Pinned to the overview; null (default) shows no pin action. */
    pinned?: boolean | null
  }>(),
  {
    digits: 1,
    revision: 0,
    stale: false,
    warnAt: null,
    critAt: null,
    target: null,
    pinned: null
  }
)
const emit = defineEmits<{ 'toggle-pin': [] }>()

const fmt = (v: number | null | undefined) =>
  typeof v === 'number' && Number.isFinite(v) ? v.toFixed(props.digits) : '—'

const level = computed<'ok' | 'warn' | 'crit' | 'none'>(() => {
  if (props.value === null) return 'none'
  if (props.critAt !== null && props.value >= props.critAt) return 'crit'
  if (props.warnAt !== null && props.value >= props.warnAt) return 'warn'
  return 'ok'
})

// The ring buffer is mutated in place; re-read its statistics with every sample.
const stats = ref<{ min: number; avg: number; max: number; count: number; spanMs: number } | null>(null)
watch(
  () => [props.value, props.buffer, props.revision] as const,
  () => {
    const count = props.buffer.length
    if (count === 0) { stats.value = null; return }
    const times = props.buffer.timesArray()
    stats.value = { min: props.buffer.min(), avg: props.buffer.avg(), max: props.buffer.max(), count, spanMs: times[count - 1]! - times[0]! }
  },
  { immediate: true }
)

const deltaToTarget = computed(() => {
  if (props.value === null || props.target === null || props.target === 0) return null
  return ((props.value - props.target) / props.target) * 100
})
</script>

<template>
  <Card
    class="border bg-card transition-colors"
    :class="{
      'border-rose-500/50': level === 'crit',
      'border-amber-500/50': level === 'warn',
      'border-border': level === 'ok' || level === 'none'
    }"
  >
    <CardContent class="p-4 space-y-2">
      <div class="flex items-center justify-between">
        <span class="text-xs font-medium text-muted-foreground">{{ label }}</span>
        <span class="flex items-center gap-1.5">
          <button
            v-if="pinned !== null"
            type="button"
            class="p-1 rounded text-muted-foreground hover:text-foreground hover:bg-muted cursor-pointer"
            :class="{ 'text-primary': pinned }"
            :aria-pressed="pinned"
            :title="t(pinned ? 'telemetry.metric.unpin' : 'telemetry.metric.pin', { metric: label })"
            :aria-label="t(pinned ? 'telemetry.metric.unpin' : 'telemetry.metric.pin', { metric: label })"
            data-testid="metric-pin"
            @click="emit('toggle-pin')"
          >
            <PinOff v-if="pinned" class="w-3.5 h-3.5" aria-hidden="true" />
            <Pin v-else class="w-3.5 h-3.5" aria-hidden="true" />
          </button>
          <component :is="icon" v-if="icon" class="w-4 h-4 text-muted-foreground" aria-hidden="true" />
        </span>
      </div>

      <div class="flex items-baseline justify-between gap-2">
        <span
          class="text-2xl font-bold tracking-tight"
          :class="{
            'text-rose-600 dark:text-rose-400': level === 'crit',
            'text-amber-600 dark:text-amber-400': level === 'warn',
            'text-foreground': level === 'ok',
            'text-muted-foreground/60': level === 'none'
          }"
        >
          {{ fmt(value) }}
        </span>
        <span class="text-xs text-muted-foreground">{{ unit }}</span>
      </div>

      <Sparkline :buffer="buffer" :revision="revision" :height="40" :reference="target" :stale="stale" :label="label" />

      <!-- A limit is a state, so it is said in words next to the colour. -->
      <div
        v-if="level === 'warn' || level === 'crit'"
        class="flex items-center gap-1 text-xs font-medium"
        :class="level === 'crit' ? 'text-rose-600 dark:text-rose-400' : 'text-amber-600 dark:text-amber-400'"
        data-testid="metric-limit"
      >
        <AlertTriangle class="w-3 h-3" aria-hidden="true" />
        <span>{{ t(level === 'crit' ? 'telemetry.metric.critical' : 'telemetry.metric.warning', { value: fmt(level === 'crit' ? critAt : warnAt), unit }) }}</span>
      </div>

      <div v-if="value === null" class="text-2xs text-muted-foreground">{{ t('telemetry.metric.notReported') }}</div>
      <div v-else class="flex items-center justify-between gap-2 text-2xs text-muted-foreground tabular-nums">
        <span v-if="stats && stats.count > 1">
          {{ stats.spanMs > 0
            ? t('telemetry.metric.statsSpan', { min: fmt(stats.min), avg: fmt(stats.avg), max: fmt(stats.max), span: formatTimeSpan(stats.spanMs) })
            : t('telemetry.metric.stats', { min: fmt(stats.min), avg: fmt(stats.avg), max: fmt(stats.max) }) }}
        </span>
        <span v-else>{{ t('telemetry.metric.collecting') }}</span>
        <span
          v-if="deltaToTarget !== null"
          :title="t('telemetry.metric.target', { value: fmt(target), unit })"
        >
          {{ t('telemetry.metric.vsTarget', { delta: `${deltaToTarget > 0 ? '+' : ''}${deltaToTarget.toFixed(0)}` }) }}
        </span>
      </div>
    </CardContent>
  </Card>
</template>
