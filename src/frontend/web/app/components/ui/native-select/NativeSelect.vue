<script setup lang="ts">
/**
 * The one styled native `<select>`. Use it only where a select is still the right control: roughly 6 to 12
 * fixed options that are rarely changed, or a compact inline editor repeated in every table row. Fewer
 * options belong in a `SegmentedControl` / `ChipGroup`, long or data-driven lists in a `SearchableSelect`.
 *
 * Attributes (`aria-label`, `data-testid`, `disabled`, `id`) land on the `<select>` itself; `class` too.
 * `v-model.number` is honoured. `block` makes it fill its container.
 */
import type { AcceptableValue } from "reka-ui"
import type { HTMLAttributes } from "vue"
import { computed } from "vue"
import { ChevronDown as ChevronDownIcon } from "lucide-vue-next"
import { cn } from "@/lib/utils"

defineOptions({
  inheritAttrs: false,
})

const props = withDefaults(defineProps<{
  modelValue?: AcceptableValue | AcceptableValue[]
  modelModifiers?: { number?: boolean, trim?: boolean }
  /** xs 28px (table rows), sm 32px (toolbars, dense forms), md 36px (default). */
  size?: 'xs' | 'sm' | 'md'
  /** Fill the container instead of hugging the content. */
  block?: boolean
  class?: HTMLAttributes["class"]
  wrapperClass?: HTMLAttributes["class"]
}>(), {
  // The value may be a list (multiple), so the rule wants an array default; an empty string is the
  // single-select default this component always had (a factory, since the type includes arrays).
  // eslint-disable-next-line vue/require-valid-default-prop
  modelValue: () => "",
  modelModifiers: () => ({}),
  size: 'md',
  block: false,
})

const emit = defineEmits<{
  "update:modelValue": [value: any]
}>()

const model = computed({
  get: () => props.modelValue,
  set: (value) => {
    if (props.modelModifiers.number && typeof value === 'string') {
      const parsed = Number.parseFloat(value)
      emit("update:modelValue", Number.isNaN(parsed) ? value : parsed)
    }
    else {
      emit("update:modelValue", value)
    }
  },
})

const sizeClass = computed(() => ({
  xs: 'h-7 rounded px-1.5 pr-6 text-xs',
  sm: 'h-8 rounded-md px-2.5 pr-7 text-xs',
  md: 'h-9 rounded-md px-3 pr-9 text-sm',
}[props.size]))
</script>

<template>
  <div
    :class="cn('group/native-select relative has-[select:disabled]:opacity-50', block ? 'w-full' : 'w-fit max-w-full', wrapperClass)"
    data-slot="native-select-wrapper"
  >
    <select
      v-bind="$attrs"
      v-model="model"
      data-slot="native-select"
      :class="cn(
        'border-input text-foreground dark:bg-input/30 dark:hover:bg-input/50 w-full min-w-0 appearance-none border bg-background transition-colors outline-none disabled:pointer-events-none disabled:cursor-not-allowed',
        'focus-visible:border-ring focus-visible:ring-ring/50 focus-visible:ring-2',
        'aria-invalid:ring-destructive/20 dark:aria-invalid:ring-destructive/40 aria-invalid:border-destructive',
        sizeClass,
        props.class,
      )"
    >
      <slot />
    </select>
    <ChevronDownIcon
      :class="cn('text-muted-foreground pointer-events-none absolute top-1/2 -translate-y-1/2 select-none', size === 'md' ? 'right-3 size-4' : 'right-1.5 size-3.5')"
      aria-hidden="true"
      data-slot="native-select-icon"
    />
  </div>
</template>
