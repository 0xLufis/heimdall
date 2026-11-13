<script setup lang="ts">
import { computed } from 'vue'
import type { LauncherResult } from '~/types/launcher'
import { highlightPositions } from '~/utils/launcher/fuzzyMatch'

/**
 * One option of the launcher's listbox: icon, highlighted title, subtitle, badge and the Alt+n
 * hint. Purely presentational; selection and actions live in the session.
 */
const props = defineProps<{
  result: LauncherResult
  optionId: string
  selected: boolean
  /** 1-based position for the Alt+n hint (only the first nine get one). */
  position: number
}>()

defineEmits<{ pick: []; hover: [] }>()

const segments = computed(() => highlightPositions(props.result.title, props.result.matches))

const TONE: Record<string, string> = {
  ok: 'text-emerald-700 dark:text-emerald-400 border-emerald-500/30 bg-emerald-500/10',
  warn: 'text-amber-700 dark:text-amber-400 border-amber-500/30 bg-amber-500/10',
  bad: 'text-rose-700 dark:text-rose-400 border-rose-500/30 bg-rose-500/10',
  muted: 'text-muted-foreground border-border bg-muted/50'
}
const badgeClass = computed(() => TONE[props.result.badgeTone ?? 'muted'])
</script>

<template>
  <div
    :id="optionId"
    role="option"
    :aria-selected="selected"
    :data-result-id="result.id"
    class="flex items-center gap-3 px-3 py-2 rounded-md cursor-pointer select-none scroll-my-2"
    :class="selected ? 'bg-accent text-accent-foreground' : 'hover:bg-muted/60'"
    @click="$emit('pick')"
    @mousemove="!selected && $emit('hover')"
  >
    <Icon :name="result.icon" class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
    <div class="min-w-0 flex-1">
      <div class="truncate text-sm">
        <template v-for="(segment, i) in segments" :key="i">
          <mark v-if="segment.match" class="bg-transparent text-primary font-semibold">{{ segment.text }}</mark>
          <template v-else>{{ segment.text }}</template>
        </template>
      </div>
      <div v-if="result.subtitle" class="truncate text-xs text-muted-foreground">{{ result.subtitle }}</div>
    </div>
    <span
      v-if="result.badge"
      class="shrink-0 max-w-[40%] truncate rounded border px-1.5 py-0.5 text-[10px] font-medium"
      :class="badgeClass"
    >{{ result.badge }}</span>
    <kbd
      v-if="position <= 9"
      class="hidden sm:inline-flex shrink-0 h-5 items-center rounded border border-border bg-background px-1 font-mono text-[10px] text-muted-foreground"
      aria-hidden="true"
    >Alt {{ position }}</kbd>
  </div>
</template>
