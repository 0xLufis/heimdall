<script setup lang="ts">
/**
 * An agent clock that is off the backend's by more than signed commands allow (`agentClockOffsetSeconds`
 * of the client PC list): how far, and that the agent rejects signed commands until its clock is
 * synchronised. Renders nothing within the tolerance or without a reading (null: no live report since
 * the backend started). `compact`: one line for the fleet table and cards, the hint as tooltip and for
 * screen readers.
 */
import { computed } from 'vue'
import { Clock } from 'lucide-vue-next'
import { agentClockSkew } from '~/utils/agentClock'

const props = defineProps<{ offsetSeconds: number | null | undefined; compact?: boolean }>()
const skew = computed(() => agentClockSkew(props.offsetSeconds))
</script>

<template>
  <span
    v-if="skew && compact"
    class="inline-flex items-center gap-1 text-xs font-medium text-amber-800 dark:text-amber-300"
    :title="skew.hint"
    data-testid="agent-clock-skew"
  >
    <Clock class="size-3 shrink-0" aria-hidden="true" />{{ skew.label }}<span class="sr-only">. {{ skew.hint }}</span>
  </span>
  <div
    v-else-if="skew"
    role="status"
    class="rounded-md border border-amber-600/40 bg-amber-500/10 px-3 py-2 text-[13px] text-amber-900 dark:text-amber-200"
    data-testid="agent-clock-skew"
  >
    <p class="flex items-center gap-1.5 font-medium"><Clock class="size-3.5 shrink-0" aria-hidden="true" />{{ skew.label }}</p>
    <p class="mt-0.5">{{ skew.hint }}</p>
  </div>
</template>
