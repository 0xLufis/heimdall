<script setup lang="ts">
/**
 * Split layout of a detail page: a main column and a narrow facts rail. From `xl` up the rail sits
 * to the right (20rem) and stays in view while the main column scrolls; below that it stacks above
 * or below the main column.
 *
 * Props
 *  - railFirst  when stacked, show the rail before the main column (identity facts first on a phone)
 * Slots: default (main column), rail.
 */
withDefaults(defineProps<{ railFirst?: boolean }>(), { railFirst: false })
</script>

<template>
  <div class="grid grid-cols-1 gap-6 xl:grid-cols-[minmax(0,1fr)_20rem] xl:items-start">
    <div class="min-w-0 space-y-6" :class="railFirst ? 'order-2 xl:order-1' : ''" data-detail-main>
      <slot />
    </div>
    <aside
      v-if="$slots.rail"
      class="min-w-0 space-y-5 xl:sticky xl:top-[calc(var(--header-height,3.5rem)+1rem)]"
      :class="railFirst ? 'order-1 xl:order-2' : ''"
      data-detail-rail
    >
      <slot name="rail" />
    </aside>
  </div>
</template>
