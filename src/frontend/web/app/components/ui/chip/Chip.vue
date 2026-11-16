<script setup lang="ts">
/**
 * A single on/off chip (`v-model` boolean, `aria-pressed`), for a lone filter toggle such as
 * "Only mine" or "Show archived". For a set of chips use `ChipGroup`; for a setting use `Switch`.
 */
import type { Component, HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'

const props = withDefaults(defineProps<{
  modelValue?: boolean
  icon?: Component
  size?: 'sm' | 'md' | 'lg'
  disabled?: boolean
  class?: HTMLAttributes['class']
}>(), {
  modelValue: false,
  size: 'md',
  disabled: false,
})

const emit = defineEmits<{ 'update:modelValue': [value: boolean] }>()

const sizeClass = { sm: 'h-6 px-2 text-xs gap-1', md: 'h-7 px-2.5 text-xs gap-1.5', lg: 'h-9 px-3.5 text-sm gap-2' }
</script>

<template>
  <button
    type="button"
    data-slot="chip"
    :aria-pressed="modelValue"
    :data-state="modelValue ? 'on' : 'off'"
    :disabled="disabled"
    :class="cn(
      'inline-flex shrink-0 items-center justify-center rounded-md border font-medium whitespace-nowrap select-none transition-colors outline-none',
      'focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-1 focus-visible:ring-offset-background',
      'disabled:cursor-not-allowed disabled:opacity-50',
      sizeClass[size],
      modelValue
        ? 'bg-primary text-primary-foreground border-primary'
        : 'bg-transparent text-muted-foreground border-border hover:bg-muted hover:text-foreground',
      props.class,
    )"
    @click="emit('update:modelValue', !modelValue)"
  >
    <component :is="icon" v-if="icon" class="size-3.5 shrink-0" aria-hidden="true" />
    <slot />
  </button>
</template>
