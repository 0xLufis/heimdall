<script setup lang="ts">
import { Skeleton } from '~/components/ui/skeleton'
import { skeletonWidth } from '~/utils/pageSkeleton'

withDefaults(defineProps<{
  rows?: number
  columns?: number
  /** Search field and filter buttons above the table. */
  toolbar?: boolean
}>(), { rows: 8, columns: 5, toolbar: true })
</script>

<template>
  <div data-skeleton-part="table" class="space-y-4">
    <div v-if="toolbar" class="flex flex-col sm:flex-row gap-2 sm:items-center justify-between">
      <Skeleton class="h-9 w-full sm:w-72" />
      <div class="flex gap-2">
        <Skeleton class="h-9 w-24" />
        <Skeleton class="h-9 w-24" />
      </div>
    </div>
    <div class="rounded-xl border border-border bg-card overflow-hidden">
      <div class="flex gap-4 px-4 h-12 items-center bg-muted/40 border-b border-border">
        <div v-for="c in columns" :key="c" class="flex-1 min-w-0">
          <Skeleton class="h-3 w-20 max-w-full" />
        </div>
      </div>
      <div v-for="r in rows" :key="r" class="flex gap-4 px-4 h-14 items-center border-b border-border last:border-b-0">
        <div v-for="c in columns" :key="c" class="flex-1 min-w-0 flex items-center gap-2">
          <Skeleton v-if="c === 1" class="size-8 shrink-0 rounded-full" />
          <Skeleton class="h-4" :class="skeletonWidth(r, c)" />
        </div>
      </div>
    </div>
  </div>
</template>
