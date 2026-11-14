<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { Skeleton } from '~/components/ui/skeleton'
import { cn } from '~/lib/utils'
import { skeletonWidth } from '~/utils/pageSkeleton'

const props = withDefaults(defineProps<{
  count?: number
  /** Grid column classes of the real grid, so the placeholder wraps the same way. */
  gridClass?: HTMLAttributes['class']
  /** Card height class of the real cards. */
  cardClass?: HTMLAttributes['class']
}>(), { count: 6, gridClass: 'grid-cols-1 md:grid-cols-2 lg:grid-cols-3', cardClass: 'h-52' })
</script>

<template>
  <div data-skeleton-part="card-grid" :class="cn('grid gap-4', props.gridClass)">
    <div v-for="i in count" :key="i" :class="cn('rounded-xl border border-border bg-card p-4 flex flex-col gap-3', props.cardClass)">
      <div class="flex items-center gap-3">
        <Skeleton class="size-9 shrink-0 rounded-lg" />
        <div class="flex-1 space-y-2 min-w-0">
          <Skeleton class="h-4" :class="skeletonWidth(i)" />
          <Skeleton class="h-3 w-1/3" />
        </div>
      </div>
      <Skeleton class="h-3 w-full" />
      <Skeleton class="h-3" :class="skeletonWidth(i, 1)" />
      <div class="mt-auto flex gap-2">
        <Skeleton class="h-6 w-16 rounded-full" />
        <Skeleton class="h-6 w-20 rounded-full" />
      </div>
    </div>
  </div>
</template>
