<script setup lang="ts" generic="T extends ChoiceValue">
/**
 * Filter chips: a wrapping row of toggles for list filters and tag-like choices.
 *
 * - single (default): `v-model` is one value; radio-group semantics (one tab stop, arrow keys). Put the
 *   "All" entry in `options` (e.g. `{ value: 'all', label: 'All' }`), or set `deselectable` so that clicking
 *   the selected chip clears to `emptyValue`.
 * - `multiple`: `v-model` is an array; every chip is a toggle button (`aria-pressed`), Space / Enter toggles.
 *
 *   <ChipGroup v-model="statusFilter" :options="statusOptions" aria-label="Status" />
 *   <ChipGroup v-model="selectedTags" multiple :options="tagOptions" aria-label="Tags" />
 */
import { computed, ref, type HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'
import { type ChoiceOption, type ChoiceValue, choiceToneClass, nextEnabledIndex } from '@/lib/choice'

const props = withDefaults(defineProps<{
  modelValue?: T | T[] | null
  /** Values are compared with `===`; the value type follows `v-model`. */
  options: readonly ChoiceOption[]
  multiple?: boolean
  /** Single mode only: clicking the selected chip emits `emptyValue`. */
  deselectable?: boolean
  emptyValue?: T | null
  size?: 'sm' | 'md' | 'lg'
  /** Keep the chips on one line and scroll horizontally instead of wrapping (narrow toolbars). */
  nowrap?: boolean
  disabled?: boolean
  ariaLabel?: string
  class?: HTMLAttributes['class']
}>(), {
  multiple: false,
  deselectable: false,
  emptyValue: null,
  size: 'md',
  nowrap: false,
  disabled: false,
})

const emit = defineEmits<{
  'update:modelValue': [value: any]
  change: [value: any]
}>()

const itemRefs = ref<HTMLButtonElement[]>([])

function isSelected(option: ChoiceOption) {
  if (props.multiple) return Array.isArray(props.modelValue) && (props.modelValue as ChoiceValue[]).includes(option.value)
  return props.modelValue === option.value
}

const tabIndex = computed(() => {
  const selected = props.options.findIndex(o => isSelected(o) && !o.disabled)
  return selected >= 0 ? selected : props.options.findIndex(o => !o.disabled)
})

function update(value: unknown) {
  emit('update:modelValue', value)
  emit('change', value)
}

function toggle(option: ChoiceOption) {
  if (props.disabled || option.disabled) return
  if (props.multiple) {
    const current: ChoiceValue[] = Array.isArray(props.modelValue) ? props.modelValue : []
    update(current.includes(option.value) ? current.filter(v => v !== option.value) : [...current, option.value])
    return
  }
  if (isSelected(option)) {
    if (props.deselectable) update(props.emptyValue)
    return
  }
  update(option.value)
}

function onKeydown(event: KeyboardEvent, index: number) {
  if (props.multiple) return
  let target = -1
  if (event.key === 'ArrowRight' || event.key === 'ArrowDown') target = nextEnabledIndex(props.options, index, 1)
  else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') target = nextEnabledIndex(props.options, index, -1)
  else if (event.key === 'Home') target = nextEnabledIndex(props.options, -1, 1)
  else if (event.key === 'End') target = nextEnabledIndex(props.options, props.options.length, -1)
  else return
  event.preventDefault()
  const option = props.options[target]
  if (!option) return
  itemRefs.value[target]?.focus()
  if (!isSelected(option)) update(option.value)
}

const sizeClass = computed(() => ({
  sm: 'h-6 px-2 text-xs gap-1',
  md: 'h-7 px-2.5 text-xs gap-1.5',
  lg: 'h-9 px-3.5 text-sm gap-2',
}[props.size]))
</script>

<template>
  <div
    :role="multiple ? 'group' : 'radiogroup'"
    data-slot="chip-group"
    :aria-label="ariaLabel"
    :aria-disabled="disabled || undefined"
    :class="cn(
      'flex items-center gap-1.5',
      nowrap ? 'overflow-x-auto' : 'flex-wrap',
      disabled && 'opacity-60',
      props.class,
    )"
  >
    <button
      v-for="(option, index) in options"
      :key="String(option.value)"
      :ref="(el) => { if (el) itemRefs[index] = el as HTMLButtonElement }"
      type="button"
      data-slot="chip"
      :role="multiple ? undefined : 'radio'"
      :aria-checked="multiple ? undefined : isSelected(option)"
      :aria-pressed="multiple ? isSelected(option) : undefined"
      :title="option.title"
      :data-state="isSelected(option) ? 'on' : 'off'"
      :data-testid="option.testId"
      :disabled="disabled || option.disabled"
      :tabindex="multiple || index === tabIndex ? 0 : -1"
      :class="cn(
        'inline-flex shrink-0 items-center justify-center rounded-md border font-medium whitespace-nowrap select-none transition-colors outline-none',
        'focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-1 focus-visible:ring-offset-background',
        'disabled:cursor-not-allowed disabled:opacity-50',
        sizeClass,
        isSelected(option)
          ? (option.activeClass ?? (option.tone && option.tone !== 'neutral'
              ? choiceToneClass[option.tone]
              : 'bg-primary text-primary-foreground border-primary'))
          : 'bg-transparent text-muted-foreground border-border hover:bg-muted hover:text-foreground',
      )"
      @click="toggle(option)"
      @keydown="onKeydown($event, index)"
    >
      <slot name="option" :option="option" :active="isSelected(option)">
        <component :is="option.icon" v-if="option.icon" class="size-3.5 shrink-0" aria-hidden="true" />
        <span>{{ option.label }}</span>
        <span
          v-if="option.count !== undefined"
          class="font-mono tabular-nums opacity-70"
        >{{ option.count }}</span>
      </slot>
    </button>
  </div>
</template>
