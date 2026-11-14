<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { Skeleton } from '~/components/ui/skeleton'
import { cn } from '~/lib/utils'
import { skeletonWidth } from '~/utils/pageSkeleton'

/**
 * Placeholder rows for a real `<table>`: the table keeps its own header and borders, and only the body
 * rows are skeletons, so the loaded rows take their place without the table moving.
 */
const props = withDefaults(defineProps<{
  rows?: number
  columns?: number
  /** Padding classes of the real cells. */
  cellClass?: HTMLAttributes['class']
}>(), { rows: 4, columns: 5, cellClass: 'px-4 py-3' })
</script>

<template>
  <tr v-for="r in rows" :key="r" data-skeleton-part="table-row" aria-hidden="true">
    <td v-for="c in columns" :key="c" :class="cn(props.cellClass)">
      <Skeleton class="h-4" :class="skeletonWidth(r, c)" />
    </td>
  </tr>
</template>
