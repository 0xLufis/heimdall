<script setup lang="ts">
/**
 * What a list or section shows when it has nothing: one sentence saying what is missing, an
 * optional second line on how it gets filled, optional actions.
 *
 * Props: title, description, icon (lucide component), compact (inside a section: less padding, no border).
 * Slot: default (actions).
 */
import type { Component } from 'vue'

withDefaults(defineProps<{ title: string; description?: string; icon?: Component; compact?: boolean }>(),
  { description: '', icon: undefined, compact: false })
</script>

<template>
  <div
    class="text-center"
    :class="compact ? 'px-4 py-6' : 'px-6 py-10 rounded-lg border border-dashed border-border'"
    data-empty-state
  >
    <component :is="icon" v-if="icon" class="size-6 mx-auto mb-2 text-muted-foreground/60" aria-hidden="true" />
    <p class="text-sm text-foreground">{{ title }}</p>
    <p v-if="description" class="text-xs text-muted-foreground mt-1 max-w-prose mx-auto">{{ description }}</p>
    <div v-if="$slots.default" class="mt-3 flex flex-wrap items-center justify-center gap-2">
      <slot />
    </div>
  </div>
</template>
