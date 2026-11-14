<script setup lang="ts">
import { Skeleton } from '~/components/ui/skeleton'

withDefaults(defineProps<{
  /** Number of action buttons on the right. */
  actions?: number
  breadcrumb?: boolean
  subtitle?: boolean
}>(), { actions: 2, breadcrumb: true, subtitle: true })
</script>

<template>
  <div data-skeleton-part="page-header" class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 border-b border-border pb-5">
    <div class="space-y-2 min-w-0">
      <Skeleton v-if="breadcrumb" class="h-3 w-40" />
      <div class="flex items-center gap-3">
        <Skeleton class="size-10 shrink-0 rounded-xl" />
        <Skeleton class="h-7 w-64 max-w-[60vw]" />
      </div>
      <Skeleton v-if="subtitle" class="h-4 w-[28rem] max-w-[80vw]" />
    </div>
    <div v-if="actions > 0" class="flex flex-wrap gap-2">
      <Skeleton v-for="i in actions" :key="i" class="h-9 w-28" />
    </div>
  </div>
</template>
