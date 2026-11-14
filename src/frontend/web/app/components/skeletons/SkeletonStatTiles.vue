<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { Skeleton } from '~/components/ui/skeleton'
import { cn } from '~/lib/utils'

const props = withDefaults(defineProps<{
  count?: number
  /** Grid column classes of the real tile row. */
  gridClass?: HTMLAttributes['class']
  /**
   * `default`: label, value and caption stacked (104px tiles).
   * `compact`: an icon box beside a label and a value (the ~72px tiles of the people and admin pages).
   */
  layout?: 'default' | 'compact'
}>(), { count: 4, gridClass: 'grid-cols-2 lg:grid-cols-4', layout: 'default' })
</script>

<template>
  <div data-skeleton-part="stat-tiles" :class="cn('grid gap-4', props.gridClass)">
    <template v-if="props.layout === 'compact'">
      <div v-for="i in count" :key="i" class="rounded-2xl border border-border bg-card p-3.5 h-[72px] flex items-center gap-3">
        <Skeleton class="size-10 shrink-0 rounded-xl" />
        <div class="flex-1 min-w-0 space-y-2">
          <Skeleton class="h-2.5 w-24 max-w-full" />
          <Skeleton class="h-5 w-12" />
        </div>
      </div>
    </template>
    <template v-else>
      <div v-for="i in count" :key="i" class="rounded-xl border border-border bg-card p-4 space-y-3 h-[104px]">
        <div class="flex items-center justify-between">
          <Skeleton class="h-3 w-24" />
          <Skeleton class="size-6 rounded-md" />
        </div>
        <Skeleton class="h-7 w-16" />
        <Skeleton class="h-3 w-32 max-w-full" />
      </div>
    </template>
  </div>
</template>
