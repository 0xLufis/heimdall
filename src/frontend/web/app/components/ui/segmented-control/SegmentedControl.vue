<script setup lang="ts" generic="T extends ChoiceValue">
/**
 * One-of-few choice shown as adjacent segments (2 to about 5 short, fixed options): view mode, priority,
 * sort direction, time window. Use it instead of a `<select>` for those; for list filters use `ChipGroup`,
 * for long or data-driven lists `SearchableSelect`.
 *
 * Radio-group semantics: one tab stop, arrow keys move and select, Home / End jump.
 *
 *   <SegmentedControl v-model="view" :options="[{ value: 'board', label: 'Board', icon: Columns3 }, ...]" aria-label="View" />
 */
import { computed, ref, type HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'
import { type ChoiceOption, type ChoiceValue, choiceToneClass, nextEnabledIndex } from '@/lib/choice'

const props = withDefaults(defineProps<{
  modelValue?: T
  /** Values are compared with `===`; the value type follows `v-model`. */
  options: readonly ChoiceOption[]
  /** sm 28px, md 32px (default), lg 40px (touch / kiosk). */
  size?: 'sm' | 'md' | 'lg'
  /**
   * Stretch to the container. Segments grow to fill the row but never shrink below their label; when
   * they do not fit (a narrow column) they wrap onto a second row instead of truncating.
   */
  block?: boolean
  /** Render icons only; each option then needs `title` (or its label is used) for the accessible name. */
  iconOnly?: boolean
  /**
   * Icons only below the `sm` breakpoint (a phone), labels from `sm` up. The label stays in the DOM as screen-reader
   * text and becomes the tooltip, so every segment keeps its name. Options need icons.
   */
  compactOnPhone?: boolean
  disabled?: boolean
  ariaLabel?: string
  class?: HTMLAttributes['class']
}>(), {
  size: 'md',
  block: false,
  iconOnly: false,
  compactOnPhone: false,
  disabled: false
})

const emit = defineEmits<{
  'update:modelValue': [value: T]
  change: [value: T]
}>()

const itemRefs = ref<HTMLButtonElement[]>([])

const activeIndex = computed(() => props.options.findIndex(o => o.value === props.modelValue))
/** Roving tab stop: the selected segment, or the first enabled one when nothing is selected. */
const tabIndex = computed(() => {
  if (activeIndex.value >= 0 && !props.options[activeIndex.value]?.disabled) return activeIndex.value
  return props.options.findIndex(o => !o.disabled)
})

function select(option: ChoiceOption) {
  if (props.disabled || option.disabled || option.value === props.modelValue) return
  emit('update:modelValue', option.value as T)
  emit('change', option.value as T)
}

function onKeydown(event: KeyboardEvent, index: number) {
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
  select(option)
}

const sizeClass = computed(() => ({
  sm: 'h-6 px-2 text-xs gap-1',
  md: 'h-7 px-2.5 text-xs gap-1.5',
  lg: 'h-9 px-3.5 text-sm gap-2'
}[props.size]))
</script>

<template>
  <div
    role="radiogroup"
    data-slot="segmented-control"
    :aria-label="ariaLabel"
    :aria-disabled="disabled || undefined"
    :class="cn(
      'items-center gap-0.5 rounded-md border border-border bg-muted p-0.5 max-w-full',
      block ? 'flex w-full flex-wrap' : 'inline-flex',
      disabled && 'opacity-60',
      props.class
    )"
  >
    <button
      v-for="(option, index) in options"
      :key="String(option.value)"
      :ref="(el) => { if (el) itemRefs[index] = el as HTMLButtonElement }"
      type="button"
      role="radio"
      data-slot="segmented-control-item"
      :aria-checked="option.value === modelValue"
      :aria-label="iconOnly ? (option.title || option.label) : undefined"
      :title="option.title || (iconOnly || compactOnPhone ? option.label : undefined)"
      :data-state="option.value === modelValue ? 'on' : 'off'"
      :data-testid="option.testId"
      :disabled="disabled || option.disabled"
      :tabindex="index === tabIndex ? 0 : -1"
      :class="cn(
        'inline-flex min-w-0 items-center justify-center rounded-[5px] border border-transparent font-medium whitespace-nowrap select-none transition-colors outline-none',
        'focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-1 focus-visible:ring-offset-background',
        'disabled:cursor-not-allowed disabled:opacity-50',
        sizeClass,
        block && 'flex-auto shrink-0 px-2',
        option.value === modelValue
          ? (option.activeClass ?? choiceToneClass[option.tone ?? 'neutral'])
          : 'text-muted-foreground hover:text-foreground hover:bg-background/60 dark:hover:bg-slate-800'
      )"
      @click="select(option)"
      @keydown="onKeydown($event, index)"
    >
      <slot name="option" :option="option" :active="option.value === modelValue">
        <component :is="option.icon" v-if="option.icon" class="size-3.5 shrink-0" aria-hidden="true" />
        <span v-if="!iconOnly" :class="compactOnPhone ? 'truncate max-sm:sr-only' : 'truncate'">{{ option.label }}</span>
      </slot>
    </button>
  </div>
</template>
