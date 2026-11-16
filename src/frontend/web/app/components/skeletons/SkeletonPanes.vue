<script setup lang="ts">
import { Skeleton } from '~/components/ui/skeleton'
import { skeletonWidth } from '~/utils/pageSkeleton'

withDefaults(defineProps<{
  /**
   * `detail`: a main record column with a side panel (ticket, asset, user detail).
   * `workbench`: a list/tree on the left with an editor pane (scripts, templates, groups).
   */
  layout?: 'detail' | 'workbench'
}>(), { layout: 'detail' })
</script>

<template>
  <div v-if="layout === 'workbench'" data-skeleton-part="workbench" class="flex flex-col lg:flex-row gap-4 min-h-[28rem]">
    <div class="lg:w-72 shrink-0 rounded-lg border border-border bg-card p-3 space-y-2">
      <Skeleton class="h-9 w-full" />
      <div v-for="i in 8" :key="i" class="flex items-center gap-2 h-9 px-1">
        <Skeleton class="size-4 shrink-0" />
        <Skeleton class="h-4" :class="skeletonWidth(i)" />
      </div>
    </div>
    <div class="flex-1 min-w-0 rounded-lg border border-border bg-card p-4 space-y-4">
      <div class="flex items-center justify-between gap-2">
        <Skeleton class="h-6 w-56 max-w-[50%]" />
        <Skeleton class="h-9 w-24" />
      </div>
      <Skeleton class="h-72 w-full" />
      <div class="grid grid-cols-2 gap-3">
        <Skeleton class="h-9 w-full" />
        <Skeleton class="h-9 w-full" />
      </div>
    </div>
  </div>
  <div v-else data-skeleton-part="detail" class="grid grid-cols-1 lg:grid-cols-3 gap-6">
    <div class="lg:col-span-2 space-y-4">
      <div class="rounded-lg border border-border bg-card p-5 space-y-3">
        <div class="flex gap-2">
          <Skeleton class="h-6 w-20 rounded-full" />
          <Skeleton class="h-6 w-24 rounded-full" />
        </div>
        <Skeleton class="h-6 w-2/3" />
        <Skeleton class="h-4 w-full" />
        <Skeleton class="h-4 w-5/6" />
      </div>
      <div class="rounded-lg border border-border bg-card p-5 space-y-4">
        <Skeleton class="h-5 w-40" />
        <div v-for="i in 4" :key="i" class="flex gap-3">
          <Skeleton class="size-8 shrink-0 rounded-full" />
          <div class="flex-1 space-y-2">
            <Skeleton class="h-3 w-32" />
            <Skeleton class="h-4" :class="skeletonWidth(i)" />
          </div>
        </div>
      </div>
    </div>
    <div class="space-y-4">
      <div class="rounded-lg border border-border bg-card p-5 space-y-3">
        <Skeleton class="h-5 w-32" />
        <div v-for="i in 6" :key="i" class="flex justify-between gap-3">
          <Skeleton class="h-3 w-24" />
          <Skeleton class="h-3" :class="skeletonWidth(i, 2)" />
        </div>
      </div>
      <Skeleton class="h-40 w-full rounded-lg" />
    </div>
  </div>
</template>
