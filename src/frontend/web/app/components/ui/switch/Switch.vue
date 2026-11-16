<script setup lang="ts">
/**
 * On/off setting (`v-model` boolean). Use it for yes/no and enabled/disabled choices instead of a
 * two-option `<select>`. `role="switch"`, toggles on click, Space and Enter. Give it a visible `<Label for>`
 * or an `aria-label`.
 *
 *   <Switch id="notify" v-model="form.notify" /> <Label for="notify">Notify the owner</Label>
 */
import type { HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'

const props = withDefaults(defineProps<{
  modelValue?: boolean
  disabled?: boolean
  size?: 'sm' | 'md'
  class?: HTMLAttributes['class']
}>(), {
  modelValue: false,
  disabled: false,
  size: 'md',
})

const emit = defineEmits<{
  'update:modelValue': [value: boolean]
  change: [value: boolean]
}>()

function toggle() {
  if (props.disabled) return
  emit('update:modelValue', !props.modelValue)
  emit('change', !props.modelValue)
}
</script>

<template>
  <button
    type="button"
    role="switch"
    data-slot="switch"
    :aria-checked="modelValue"
    :data-state="modelValue ? 'checked' : 'unchecked'"
    :disabled="disabled"
    :class="cn(
      'inline-flex shrink-0 items-center rounded-full border border-transparent p-px transition-colors outline-none',
      'focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background',
      'disabled:cursor-not-allowed disabled:opacity-50',
      size === 'sm' ? 'h-4 w-7' : 'h-5 w-9',
      modelValue ? 'bg-primary' : 'bg-slate-300 dark:bg-slate-600',
      props.class,
    )"
    @click="toggle"
  >
    <span
      data-slot="switch-thumb"
      :class="cn(
        'pointer-events-none block rounded-full bg-white transition-transform',
        size === 'sm' ? 'size-3' : 'size-4',
        modelValue ? (size === 'sm' ? 'translate-x-3' : 'translate-x-4') : 'translate-x-0',
      )"
    />
  </button>
</template>
