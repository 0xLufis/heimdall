<script setup lang="ts">
import { computed } from 'vue'
import { elapsedPercent, formatMinutes, LADDER_LABEL_CLEARANCE_PCT, ladderScale, levelTone } from '~/utils/escalationMatrix'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * A row of the escalation matrix (or a ticket's ladder) on a linear time axis from ticket creation: one marker
 * per enabled level at its threshold, to scale, with round-duration ticks. With `createdAt` it also shows where
 * the ticket is now ("now" marker and the elapsed part of the track), marks reached levels and rings the current
 * one. The graphic is decorative for screen readers; the same information is in the list it renders alongside.
 */
export interface LadderStep {
  level: number
  levelId: string
  name: string
  minutes: number
  reached?: boolean
  current?: boolean
}

const props = withDefaults(defineProps<{
  steps: LadderStep[]
  /** Ticket mode: creation time of the ticket (shows the "now" position). */
  createdAt?: string | null
  /** Current time (ms) - passed by the parent's ticking clock. */
  now?: number
  /** Shared axis end in minutes (compare rows on one scale). */
  domainMinutes?: number
  /** Smaller markers, no tick labels (grid rows on narrow screens). */
  compact?: boolean
  /** Text for the screen-reader summary. */
  label?: string
}>(), { createdAt: null, now: 0, domainMinutes: undefined, compact: false, label: undefined })

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const label = computed(() => props.label ?? t('tickets.escalation.ladder.label'))

const scale = computed(() => ladderScale(props.steps.map(s => ({ level: s.level, levelId: s.levelId, minutes: s.minutes })), props.domainMinutes))
const positioned = computed(() => props.steps.map((s, i) => ({ ...s, percent: scale.value.steps[i]?.percent ?? 0, below: i % 2 === 1 })))
const nowPercent = computed(() => props.createdAt ? elapsedPercent(props.createdAt, scale.value.end, props.now || Date.now()) : null)
/** Tick labels give way to the "now" marker's own label (they printed on top of each other at the track end). */
function tickLabel(tick: { percent: number; label: string }): string {
  if (nowPercent.value !== null && tick.percent > 0 && Math.abs(nowPercent.value - tick.percent) < LADDER_LABEL_CLEARANCE_PCT) return ''
  return tick.label
}
const summary = computed(() => {
  if (props.steps.length === 0) return t('tickets.escalation.ladder.noLevel', { label: label.value })
  const steps = props.steps.map((s) => {
    const params = { level: s.level, name: s.name, duration: formatMinutes(s.minutes) }
    return s.current ? t('tickets.escalation.ladder.stepCurrent', params) : s.reached ? t('tickets.escalation.ladder.stepReached', params) : t('tickets.escalation.ladder.step', params)
  })
  return `${label.value}: ${steps.join('; ')}.`
})
</script>

<template>
  <div class="w-full" data-testid="escalation-ladder">
    <p class="sr-only">{{ summary }}</p>
    <div v-if="steps.length === 0" class="text-xs text-muted-foreground italic py-2" aria-hidden="true">
      {{ t('tickets.escalation.ladder.none') }}
    </div>
    <div v-else aria-hidden="true" :class="compact ? 'pt-5 pb-5 px-3' : 'pt-6 pb-9 px-4'">
      <div class="relative h-2">
        <!-- track and elapsed part -->
        <div class="absolute inset-0 rounded-full bg-muted" />
        <div
          v-if="nowPercent !== null"
          class="absolute inset-y-0 left-0 rounded-full bg-orange-300/70 dark:bg-orange-800/70"
          :style="{ width: `${nowPercent}%` }"
          data-testid="ladder-elapsed"
        />
        <!-- ticks -->
        <template v-if="!compact">
          <div
            v-for="tick in scale.ticks"
            :key="tick.minutes"
            class="absolute top-3 text-2xs tabular-nums text-muted-foreground whitespace-nowrap"
            :class="tick.percent >= 99 ? '-translate-x-full text-right' : tick.percent <= 1 ? '' : '-translate-x-1/2'"
            :style="{ left: `${tick.percent}%` }"
          >
            <span class="block mb-0.5 h-1.5 w-px bg-border" :class="tick.percent >= 99 ? 'ml-auto' : tick.percent <= 1 ? '' : 'mx-auto'" />{{ tickLabel(tick) }}
          </div>
        </template>
        <!-- now -->
        <div
          v-if="nowPercent !== null"
          class="absolute -top-2 -translate-x-1/2 flex flex-col items-center"
          :style="{ left: `${nowPercent}%` }"
          data-testid="ladder-now"
        >
          <span class="h-6 w-0.5 rounded bg-foreground" />
          <span class="mt-0.5 text-xs font-semibold text-foreground">{{ t('tickets.escalation.ladder.now') }}</span>
        </div>
        <!-- level markers -->
        <div
          v-for="step in positioned"
          :key="step.levelId"
          class="absolute top-1/2 -translate-x-1/2 -translate-y-1/2 flex flex-col items-center"
          :style="{ left: `${step.percent}%` }"
          :title="t('tickets.escalation.ladder.marker', { level: step.level, name: step.name, duration: formatMinutes(step.minutes) })"
          :data-level="step.level"
        >
          <span
            class="flex items-center justify-center rounded-full border font-bold tabular-nums ring-2 ring-background"
            :class="[
              levelTone(step.level),
              compact ? 'size-5 text-2xs' : 'size-7 text-2xs',
              step.current ? 'outline-2 outline-offset-2 outline-foreground' : '',
              step.reached === false && createdAt ? 'opacity-60' : ''
            ]"
          >L{{ step.level }}</span>
          <span
            class="absolute whitespace-nowrap text-xs font-medium tabular-nums text-foreground/80"
            :class="step.below ? (compact ? 'top-6' : 'top-8') : (compact ? '-top-4' : '-top-5')"
          >{{ formatMinutes(step.minutes) }}</span>
        </div>
      </div>
    </div>
  </div>
</template>
