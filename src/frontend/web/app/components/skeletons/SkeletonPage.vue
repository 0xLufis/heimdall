<script setup lang="ts">
import type { PageSkeletonVariant } from '~/utils/pageSkeleton'
import { Skeleton } from '~/components/ui/skeleton'
import SkeletonPageHeader from './SkeletonPageHeader.vue'
import SkeletonStatTiles from './SkeletonStatTiles.vue'
import SkeletonTable from './SkeletonTable.vue'
import SkeletonCardGrid from './SkeletonCardGrid.vue'
import SkeletonPanes from './SkeletonPanes.vue'

withDefaults(defineProps<{
  variant?: PageSkeletonVariant
  /** Leave out the page header when the page renders its real header around the skeleton. */
  header?: boolean
  label?: string
}>(), { variant: 'table', header: true, label: 'Loading…' })
</script>

<template>
  <div class="space-y-6" role="status" aria-busy="true" aria-live="polite" :data-skeleton="variant">
    <span class="sr-only">{{ label }}</span>
    <template v-if="variant === 'overview'">
      <div v-if="header" class="rounded-2xl border border-border bg-card p-6 space-y-3">
        <Skeleton class="h-4 w-32" />
        <Skeleton class="h-8 w-80 max-w-full" />
        <Skeleton class="h-4 w-[32rem] max-w-full" />
      </div>
      <Skeleton class="h-12 w-full max-w-4xl mx-auto rounded-xl" />
      <SkeletonStatTiles />
      <SkeletonCardGrid :count="3" card-class="h-64" />
    </template>
    <template v-else>
      <SkeletonPageHeader v-if="header" :actions="variant === 'detail' ? 3 : 2" />
      <template v-if="variant === 'table'">
        <SkeletonStatTiles />
        <SkeletonTable />
      </template>
      <template v-else-if="variant === 'cards'">
        <SkeletonStatTiles />
        <SkeletonCardGrid />
      </template>
      <SkeletonPanes v-else-if="variant === 'detail'" layout="detail" />
      <SkeletonPanes v-else-if="variant === 'workbench'" layout="workbench" />
      <template v-else-if="variant === 'charts'">
        <SkeletonStatTiles />
        <SkeletonCardGrid :count="4" grid-class="grid-cols-1 xl:grid-cols-2" card-class="h-72" />
      </template>
      <div v-else-if="variant === 'form'" data-skeleton-part="form" class="max-w-3xl rounded-xl border border-border bg-card p-6 space-y-5">
        <div v-for="i in 5" :key="i" class="space-y-2">
          <Skeleton class="h-3 w-32" />
          <Skeleton class="h-9 w-full" />
        </div>
        <Skeleton class="h-9 w-32 ml-auto" />
      </div>
      <Skeleton v-else-if="variant === 'canvas'" data-skeleton-part="canvas" class="h-[calc(100vh-14rem)] min-h-[24rem] w-full rounded-xl" />
    </template>
  </div>
</template>
