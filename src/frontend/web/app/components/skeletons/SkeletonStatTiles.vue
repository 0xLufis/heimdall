<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { Skeleton } from '~/components/ui/skeleton'
import { cn } from '~/lib/utils'

const props = withDefaults(defineProps<{
  count?: number
  /** Grid column classes of the real tile row. */
  gridClass?: HTMLAttributes['class']
}>(), { count: 4, gridClass: 'grid-cols-2 lg:grid-cols-4' })
</script>

<template>
  <div data-skeleton-part="stat-tiles" :class="cn('grid gap-4', props.gridClass)">
    <div v-for="i in count" :key="i" class="rounded-xl border border-border bg-card p-4 space-y-3 h-[104px]">
      <div class="flex items-center justify-between">
        <Skeleton class="h-3 w-24" />
        <Skeleton class="size-6 rounded-md" />
      </div>
      <Skeleton class="h-7 w-16" />
      <Skeleton class="h-3 w-32 max-w-full" />
    </div>
  </div>
</template>
