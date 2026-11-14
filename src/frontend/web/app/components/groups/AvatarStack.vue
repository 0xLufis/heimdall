<script setup lang="ts">
import { computed } from 'vue'
import { initials } from '~/utils/dedicationMatrix'

/** Overlapping initials of a team's members, with a "+n" chip beyond `max`. */
const props = withDefaults(defineProps<{
  people: Array<{ userId: string; userName?: string | null }>
  max?: number
}>(), { max: 5 })

const shown = computed(() => props.people.slice(0, props.max))
const rest = computed(() => Math.max(0, props.people.length - props.max))
const PALETTE = ['bg-sky-500/15 text-sky-700 dark:text-sky-300', 'bg-violet-500/15 text-violet-700 dark:text-violet-300',
  'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300', 'bg-amber-500/15 text-amber-700 dark:text-amber-300',
  'bg-rose-500/15 text-rose-700 dark:text-rose-300', 'bg-indigo-500/15 text-indigo-700 dark:text-indigo-300']
const tone = (id: string) => PALETTE[[...id].reduce((sum, ch) => sum + ch.charCodeAt(0), 0) % PALETTE.length]
</script>

<template>
  <div class="flex items-center" :aria-label="`${people.length} members`">
    <span v-if="people.length === 0" class="text-xs text-muted-foreground italic">No members</span>
    <span
      v-for="p in shown"
      :key="p.userId"
      :title="p.userName || p.userId"
      :class="tone(p.userId)"
      class="-ml-1.5 first:ml-0 inline-flex size-7 items-center justify-center rounded-full border-2 border-card text-[10px] font-bold"
    >{{ initials(p.userName || p.userId) }}</span>
    <span v-if="rest > 0" class="-ml-1.5 inline-flex size-7 items-center justify-center rounded-full border-2 border-card bg-muted text-[10px] font-bold text-muted-foreground">+{{ rest }}</span>
  </div>
</template>
