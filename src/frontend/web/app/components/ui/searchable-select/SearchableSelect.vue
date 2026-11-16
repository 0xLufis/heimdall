<script setup lang="ts" generic="V extends string | number">
/**
 * The combobox for long or data-driven lists (stations, users, organisations, templates, time zones):
 * a button that opens a popover with a filter box and a keyboard-navigable list. Values are option ids.
 *
 * Use it wherever a `<select>` would hold more than about a dozen entries or entries loaded from the API.
 * For free text with suggestions and async lookup (ticket targets) use `common/SearchableTargetCombobox`.
 *
 *   <SearchableSelect v-model="form.stationId" :options="stations.map(s => ({ id: s.id, label: s.name, sublabel: s.line }))"
 *     placeholder="Select station" clearable />
 *
 * Keyboard: Enter / Space / ArrowDown opens; typing filters; ArrowUp / ArrowDown move; Enter selects; Escape closes.
 */
import { computed, nextTick, ref, watch, type HTMLAttributes } from 'vue'
import { Check, ChevronsUpDown, Plus, Search, X } from 'lucide-vue-next'
import { cn } from '@/lib/utils'
import type { SearchableSelectOption } from '@/lib/choice'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'

defineOptions({ inheritAttrs: false })

const props = withDefaults(defineProps<{
  modelValue?: V | '' | null
  options: readonly SearchableSelectOption[]
  placeholder?: string
  searchPlaceholder?: string
  emptyMessage?: string
  /** Offer the typed text as a value when it matches no option (the value is then the text itself). */
  allowCustom?: boolean
  /** Show a clear button; clearing emits `emptyValue`. */
  clearable?: boolean
  emptyValue?: V | '' | null
  disabled?: boolean
  /** sm 32px, md 36px (default). */
  size?: 'sm' | 'md'
  id?: string
  ariaLabel?: string
  /** Classes for the wrapper (width, grid placement). Other attributes (`data-testid`, `aria-*`) go to the trigger button. */
  class?: HTMLAttributes['class']
  triggerClass?: HTMLAttributes['class']
  /** Most rows rendered at once; type to narrow a longer list. */
  maxVisible?: number
}>(), {
  modelValue: null,
  placeholder: 'Select…',
  searchPlaceholder: 'Type to filter…',
  emptyMessage: 'No matches',
  allowCustom: false,
  clearable: false,
  emptyValue: null,
  disabled: false,
  size: 'md',
  maxVisible: 100,
})

const emit = defineEmits<{
  'update:modelValue': [value: any]
  change: [value: any]
}>()

const open = ref(false)
const query = ref('')
const highlighted = ref(0)
const inputRef = ref<HTMLInputElement | null>(null)
const listRef = ref<HTMLElement | null>(null)
const listId = `searchable-select-${Math.random().toString(36).slice(2, 9)}`

function normalize(text: unknown): string {
  return String(text ?? '').normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase()
}

const hasValue = computed(() => props.modelValue !== null && props.modelValue !== undefined && props.modelValue !== '')

const selectedOption = computed(() => props.options.find(o => o.id === props.modelValue))
const selectedLabel = computed(() => selectedOption.value?.label ?? (hasValue.value ? String(props.modelValue) : ''))

const matches = computed(() => {
  const q = normalize(query.value.trim())
  if (!q) return props.options
  return props.options.filter(o =>
    normalize(o.label).includes(q) || normalize(o.id).includes(q) || (o.sublabel ? normalize(o.sublabel).includes(q) : false))
})
const visible = computed(() => matches.value.slice(0, props.maxVisible))
const hiddenCount = computed(() => matches.value.length - visible.value.length)

const showCustom = computed(() => {
  if (!props.allowCustom) return false
  const q = normalize(query.value.trim())
  return q.length > 0 && !props.options.some(o => normalize(o.label) === q || normalize(o.id) === q)
})
/** Rows the arrow keys walk over: the visible options, then the "use typed text" row. */
const rowCount = computed(() => visible.value.length + (showCustom.value ? 1 : 0))

watch(open, async (isOpen) => {
  if (!isOpen) return
  query.value = ''
  const current = visible.value.findIndex(o => o.id === props.modelValue)
  highlighted.value = current >= 0 ? current : 0
  await nextTick()
  inputRef.value?.focus()
  scrollToHighlighted()
})

watch(query, () => { highlighted.value = 0 })

function scrollToHighlighted() {
  const el = listRef.value?.querySelector<HTMLElement>(`[data-index="${highlighted.value}"]`)
  el?.scrollIntoView?.({ block: 'nearest' })
}

function commit(value: unknown) {
  emit('update:modelValue', value)
  emit('change', value)
  open.value = false
}

function selectOption(option: SearchableSelectOption) {
  if (option.disabled) return
  commit(option.id)
}

function selectCustom() {
  const text = query.value.trim()
  if (text) commit(text)
}

function clear() {
  emit('update:modelValue', props.emptyValue)
  emit('change', props.emptyValue)
}

function onInputKeydown(event: KeyboardEvent) {
  if (event.key === 'ArrowDown') {
    event.preventDefault()
    if (rowCount.value) highlighted.value = (highlighted.value + 1) % rowCount.value
    nextTick(scrollToHighlighted)
  } else if (event.key === 'ArrowUp') {
    event.preventDefault()
    if (rowCount.value) highlighted.value = (highlighted.value - 1 + rowCount.value) % rowCount.value
    nextTick(scrollToHighlighted)
  } else if (event.key === 'Home') {
    highlighted.value = 0
    nextTick(scrollToHighlighted)
  } else if (event.key === 'End') {
    highlighted.value = Math.max(0, rowCount.value - 1)
    nextTick(scrollToHighlighted)
  } else if (event.key === 'Enter') {
    event.preventDefault()
    const option = visible.value[highlighted.value]
    if (option) selectOption(option)
    else if (showCustom.value) selectCustom()
  }
}
</script>

<template>
  <Popover v-model:open="open">
    <div data-slot="searchable-select" :class="cn('relative w-full min-w-0', props.class)">
      <PopoverTrigger as-child>
        <button
          v-bind="$attrs"
          :id="id"
          type="button"
          role="combobox"
          aria-haspopup="listbox"
          :aria-expanded="open"
          :aria-controls="listId"
          :aria-label="ariaLabel"
          :disabled="disabled"
          :class="cn(
            'flex w-full min-w-0 items-center justify-between gap-2 rounded-md border border-input bg-background text-left text-foreground transition-colors outline-none',
            'hover:bg-muted/50 focus-visible:border-ring focus-visible:ring-2 focus-visible:ring-ring/50',
            'disabled:cursor-not-allowed disabled:opacity-50 dark:bg-input/30',
            size === 'sm' ? 'h-8 px-2.5 text-xs' : 'h-9 px-3 text-sm',
            clearable && hasValue ? 'pr-14' : 'pr-8',
            triggerClass,
          )"
        >
          <span :class="cn('truncate', !hasValue && 'text-muted-foreground')">{{ selectedLabel || placeholder }}</span>
        </button>
      </PopoverTrigger>
      <button
        v-if="clearable && hasValue && !disabled"
        type="button"
        aria-label="Clear selection"
        title="Clear selection"
        class="absolute top-1/2 right-7 -translate-y-1/2 rounded p-0.5 text-muted-foreground outline-none hover:bg-muted hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring"
        @click.stop="clear"
      >
        <X class="size-3.5" />
      </button>
      <ChevronsUpDown class="pointer-events-none absolute top-1/2 right-2.5 size-3.5 -translate-y-1/2 text-muted-foreground" aria-hidden="true" />
    </div>

    <PopoverContent
      align="start"
      class="w-(--reka-popover-trigger-width) min-w-60 max-w-[calc(100vw-2rem)] overflow-hidden rounded-md p-0"
    >
      <div class="flex items-center gap-2 border-b border-border px-2.5">
        <Search class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
        <input
          ref="inputRef"
          v-model="query"
          type="text"
          role="searchbox"
          autocomplete="off"
          :placeholder="searchPlaceholder"
          :aria-controls="listId"
          :aria-activedescendant="rowCount ? `${listId}-${highlighted}` : undefined"
          class="h-9 w-full bg-transparent text-sm outline-none placeholder:text-muted-foreground"
          @keydown="onInputKeydown"
        >
      </div>

      <ul
        :id="listId"
        ref="listRef"
        role="listbox"
        class="max-h-64 overflow-y-auto p-1"
      >
        <li
          v-for="(option, index) in visible"
          :id="`${listId}-${index}`"
          :key="String(option.id)"
          role="option"
          :data-index="index"
          :aria-selected="option.id === modelValue"
          :aria-disabled="option.disabled || undefined"
          :class="cn(
            'flex cursor-pointer items-center justify-between gap-2 rounded px-2 py-1.5 text-sm',
            index === highlighted ? 'bg-accent text-accent-foreground' : 'text-foreground',
            option.disabled && 'cursor-not-allowed opacity-50',
          )"
          @mousemove="highlighted = index"
          @click="selectOption(option)"
        >
          <span class="min-w-0">
            <span class="block truncate">{{ option.label }}</span>
            <span v-if="option.sublabel" class="block truncate text-xs text-muted-foreground">{{ option.sublabel }}</span>
          </span>
          <Check v-if="option.id === modelValue" class="size-3.5 shrink-0 text-foreground" aria-hidden="true" />
        </li>

        <li
          v-if="showCustom"
          :id="`${listId}-${visible.length}`"
          role="option"
          :data-index="visible.length"
          aria-selected="false"
          :class="cn(
            'flex cursor-pointer items-center gap-2 rounded px-2 py-1.5 text-sm',
            highlighted === visible.length ? 'bg-accent text-accent-foreground' : 'text-foreground',
          )"
          @mousemove="highlighted = visible.length"
          @click="selectCustom"
        >
          <Plus class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
          <span class="truncate">Use “{{ query.trim() }}”</span>
        </li>

        <li v-if="rowCount === 0" role="presentation" class="px-2 py-4 text-center text-xs text-muted-foreground">
          {{ emptyMessage }}
        </li>
        <li v-if="hiddenCount > 0" role="presentation" class="px-2 py-1.5 text-xs text-muted-foreground">
          {{ hiddenCount }} more — type to narrow the list
        </li>
      </ul>
    </PopoverContent>
  </Popover>
</template>
