<script setup lang="ts">
/**
 * Free-text field with suggestions: the value is the typed or picked *label* (not an id), the list can be
 * loaded on demand through `queryFn`, and with `allowCustom` any typed text is accepted. Used for ticket
 * targets and delegation parties. `select` carries the picked item (or `{ isCustom: true }`).
 *
 * For choosing one id out of a known list, use `ui/searchable-select` instead.
 *
 * Keyboard: ArrowDown / Enter opens; arrows move; Enter picks the highlighted row (or the typed text); Escape reverts.
 */
import { ref, computed, watch, onMounted, onUnmounted } from 'vue'
import { Search, X, Check, ChevronsUpDown, User, Cpu, GitBranch, Layers, Lock, PlusCircle } from 'lucide-vue-next'
import { roleLabel } from '~/utils/roles'

export interface TargetItem {
  id: string
  label: string
  sublabel?: string
  badge?: string
  badgeColor?: string
  category?: string
  isOutOfOffice?: boolean
  role?: string
  raw?: any
}

const props = withDefaults(defineProps<{
  modelValue?: string
  placeholder?: string
  disabled?: boolean
  disabledReason?: string
  options?: TargetItem[]
  queryFn?: (query: string) => Promise<TargetItem[]>
  categoryLabel?: string
  iconType?: 'user' | 'machine' | 'group' | 'technology' | 'default'
  allowCustom?: boolean
  customNotice?: string
}>(), {
  modelValue: '',
  placeholder: 'Type or search target...',
  disabled: false,
  disabledReason: '',
  options: () => [],
  categoryLabel: 'Targets',
  iconType: 'default',
  allowCustom: true,
  customNotice: 'Undefined / Custom Target'
})

const emit = defineEmits<{
  (e: 'update:modelValue', val: string): void
  (e: 'select', item: TargetItem | { id: string; label: string; isCustom: true; raw?: any }): void
  (e: 'clear'): void
}>()

const isOpen = ref(false)
const highlightedIndex = ref(-1)
const rootRef = ref<HTMLElement | null>(null)
const listId = `target-combobox-${Math.random().toString(36).slice(2, 9)}`
const internalOptions = ref<TargetItem[]>([])
const isLoading = ref(false)

// Sync external options
watch(() => props.options, (newOpts) => {
  if (newOpts && newOpts.length > 0) {
    internalOptions.value = newOpts
  }
}, { immediate: true })

async function runQuery(search: string) {
  if (props.queryFn) {
    isLoading.value = true
    try {
      internalOptions.value = await props.queryFn(search)
    } catch (err) {
      console.warn('Error querying target options:', err)
    } finally {
      isLoading.value = false
    }
  }
}

onMounted(() => {
  if (props.queryFn && internalOptions.value.length === 0) {
    runQuery('')
  }
  if (typeof window !== 'undefined') {
    window.addEventListener('click', handleClickOutside)
  }
})

onUnmounted(() => {
  if (typeof window !== 'undefined') {
    window.removeEventListener('click', handleClickOutside)
  }
})

function handleClickOutside(event: MouseEvent) {
  if (rootRef.value && event.target instanceof Node && !rootRef.value.contains(event.target)) {
    isOpen.value = false
    isEditing.value = false
    searchQuery.value = props.modelValue || ''
  }
}

const searchQuery = ref(props.modelValue || '')
const isEditing = ref(false)

watch(() => props.modelValue, (newVal) => {
  if (!isEditing.value) {
    searchQuery.value = newVal || ''
  }
})

function handleInput(e: Event) {
  const val = (e.target as HTMLInputElement).value
  searchQuery.value = val
  isEditing.value = true
  if (!isOpen.value) isOpen.value = true
  highlightedIndex.value = 0
  if (props.queryFn) {
    runQuery(val)
  }
}

function normalizeText(text: string): string {
  return (text || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase()
}

// Filtered options based on query
const filteredOptions = computed(() => {
  const rawQuery = (searchQuery.value || '').trim()
  if (!rawQuery) {
    return internalOptions.value.slice(0, 12)
  }
  const query = normalizeText(rawQuery)
  return internalOptions.value.filter((item) => {
    const matchLabel = normalizeText(item.label).includes(query)
    const matchSublabel = item.sublabel ? normalizeText(item.sublabel).includes(query) : false
    const matchId = normalizeText(item.id).includes(query)
    const matchCategory = item.category ? normalizeText(item.category).includes(query) : false
    const matchRole = item.role ? normalizeText(item.role).includes(query) : false
    return matchLabel || matchSublabel || matchId || matchCategory || matchRole
  }).slice(0, 15)
})

// Can show custom option if user typed something that doesn't match exactly
const showCustomOption = computed(() => {
  if (!props.allowCustom) return false
  const query = (searchQuery.value || '').trim()
  return query.length > 0 && !filteredOptions.value.some(o => o.label.toLowerCase() === query.toLowerCase() || o.id.toLowerCase() === query.toLowerCase())
})

// Total items in dropdown including custom option if shown
const totalSelectableCount = computed(() => {
  return filteredOptions.value.length + (showCustomOption.value ? 1 : 0)
})

function selectItem(item: TargetItem) {
  searchQuery.value = item.label
  isEditing.value = false
  emit('update:modelValue', item.label)
  emit('select', item)
  isOpen.value = false
}

function selectCustomText() {
  const customStr = (searchQuery.value || '').trim()
  if (customStr) {
    emit('update:modelValue', customStr)
    emit('select', {
      id: customStr,
      label: customStr,
      isCustom: true
    })
  }
  isEditing.value = false
  isOpen.value = false
}

function handleInputFocus() {
  if (!props.disabled) {
    isOpen.value = true
    if (props.queryFn && internalOptions.value.length === 0) {
      runQuery(searchQuery.value)
    }
  }
}

function onKeyDown(e: KeyboardEvent) {
  if (props.disabled) return

  if (!isOpen.value) {
    if (e.key === 'ArrowDown' || e.key === 'Enter') {
      isOpen.value = true
      e.preventDefault()
    }
    return
  }

  if (e.key === 'ArrowDown') {
    e.preventDefault()
    if (highlightedIndex.value < totalSelectableCount.value - 1) {
      highlightedIndex.value++
    }
  } else if (e.key === 'ArrowUp') {
    e.preventDefault()
    if (highlightedIndex.value > 0) {
      highlightedIndex.value--
    }
  } else if (e.key === 'Enter') {
    e.preventDefault()
    const highlighted = highlightedIndex.value >= 0 ? filteredOptions.value[highlightedIndex.value] : undefined
    const firstOption = filteredOptions.value[0]
    if (highlighted) {
      selectItem(highlighted)
    } else if (showCustomOption.value) {
      selectCustomText()
    } else if (firstOption) {
      selectItem(firstOption)
    } else {
      isOpen.value = false
      isEditing.value = false
    }
  } else if (e.key === 'Escape') {
    isOpen.value = false
    isEditing.value = false
    searchQuery.value = props.modelValue || ''
  }
}

function isCurrent(item: TargetItem) {
  const current = (props.modelValue || '').toLowerCase()
  return !!current && (item.label.toLowerCase() === current || item.id.toLowerCase() === current)
}

function clear() {
  searchQuery.value = ''
  isEditing.value = false
  emit('update:modelValue', '')
  emit('clear')
  if (props.queryFn) runQuery('')
}
</script>

<template>
  <div ref="rootRef" class="relative w-full">
    <div class="relative flex items-center">
      <div class="absolute left-2.5 flex items-center pointer-events-none text-muted-foreground">
        <Lock v-if="disabled" class="size-3.5 text-amber-600 dark:text-amber-400" />
        <User v-else-if="iconType === 'user'" class="size-3.5" />
        <Cpu v-else-if="iconType === 'machine'" class="size-3.5" />
        <GitBranch v-else-if="iconType === 'group'" class="size-3.5" />
        <Layers v-else-if="iconType === 'technology'" class="size-3.5" />
        <Search v-else class="size-3.5" />
      </div>

      <input
        :value="isEditing ? searchQuery : (modelValue || '')"
        type="text"
        role="combobox"
        autocomplete="off"
        aria-autocomplete="list"
        :aria-expanded="isOpen && !disabled"
        :aria-controls="listId"
        :aria-activedescendant="isOpen && highlightedIndex >= 0 ? `${listId}-${highlightedIndex}` : undefined"
        :placeholder="placeholder"
        :disabled="disabled"
        @input="handleInput"
        @focus="handleInputFocus"
        @keydown="onKeyDown"
        class="h-9 w-full rounded-md border bg-background pl-8 pr-14 text-sm text-foreground placeholder:text-muted-foreground outline-none transition-colors dark:bg-input/30"
        :class="[
          disabled
            ? 'border-amber-500/40 bg-amber-500/10 text-muted-foreground cursor-not-allowed'
            : 'border-input focus:border-ring focus:ring-2 focus:ring-ring/50'
        ]"
      />

      <div class="absolute right-1.5 flex items-center gap-0.5">
        <button
          v-if="modelValue && !disabled"
          type="button"
          @click="clear"
          class="p-1 rounded text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
          tabindex="-1"
          title="Clear"
          aria-label="Clear"
        >
          <X class="size-3.5" />
        </button>

        <button
          v-if="!disabled"
          type="button"
          @click="isOpen = !isOpen; if (isOpen) handleInputFocus()"
          class="p-1 rounded text-muted-foreground hover:text-foreground transition-colors cursor-pointer"
          tabindex="-1"
          title="Toggle Suggestions"
          aria-label="Toggle suggestions"
        >
          <ChevronsUpDown class="size-3.5" />
        </button>
      </div>
    </div>

    <!-- Disabled Helper / Policy Notification -->
    <div v-if="disabled && disabledReason" class="mt-1 flex items-center gap-1.5 text-xs text-amber-700 dark:text-amber-400">
      <Lock class="size-3 shrink-0" />
      <span>{{ disabledReason }}</span>
    </div>

    <!-- Floating Suggestions Dropdown -->
    <div
      v-if="isOpen && !disabled"
      class="absolute z-50 left-0 right-0 mt-1 bg-popover text-popover-foreground border border-border rounded-md shadow-md overflow-hidden max-h-64 overflow-y-auto"
    >
      <div class="px-2.5 py-1.5 border-b border-border flex items-center justify-between text-xs text-muted-foreground">
        <span class="flex items-center gap-1.5">
          <span>{{ categoryLabel }}</span>
          <span v-if="isLoading">(Loading...)</span>
        </span>
        <span v-if="filteredOptions.length > 0" class="font-mono tabular-nums">
          {{ filteredOptions.length }} suggested
        </span>
      </div>

      <div v-if="filteredOptions.length === 0 && !showCustomOption" class="p-4 text-center text-xs text-muted-foreground">
        No suggestions available. Type free-text directly.
      </div>

      <ul v-if="filteredOptions.length > 0" :id="listId" role="listbox" class="p-1">
        <li
          v-for="(item, idx) in filteredOptions"
          :id="`${listId}-${idx}`"
          :key="item.id"
          role="option"
          :aria-selected="isCurrent(item)"
          @click="selectItem(item)"
          @mouseenter="highlightedIndex = idx"
          class="px-2 py-1.5 rounded text-sm flex items-center justify-between gap-2 cursor-pointer"
          :class="highlightedIndex === idx ? 'bg-accent text-accent-foreground' : 'text-foreground'"
        >
          <div class="flex items-center gap-2 min-w-0 flex-1">
            <span class="text-muted-foreground shrink-0">
              <User v-if="item.role || iconType === 'user'" class="size-3.5" />
              <Cpu v-else-if="iconType === 'machine'" class="size-3.5" />
              <GitBranch v-else-if="iconType === 'group'" class="size-3.5" />
              <Layers v-else class="size-3.5" />
            </span>

            <div class="min-w-0 flex-1">
              <div class="flex items-center gap-1.5 flex-wrap">
                <span class="truncate" :class="isCurrent(item) ? 'font-semibold' : 'font-medium'">
                  {{ item.label }}
                </span>

                <span
                  v-if="item.badge || item.role"
                  class="px-1.5 py-0.5 text-2xs leading-none rounded border"
                  :class="item.badgeColor || 'border-border bg-muted text-muted-foreground'"
                >
                  {{ item.badge || roleLabel(item.role) }}
                </span>

                <span
                  v-if="item.isOutOfOffice"
                  class="px-1.5 py-0.5 text-2xs leading-none rounded border border-amber-500/40 bg-amber-500/10 text-amber-800 dark:text-amber-300"
                >
                  Out of Office
                </span>
              </div>

              <p v-if="item.sublabel" class="text-xs text-muted-foreground truncate">
                {{ item.sublabel }}
              </p>
            </div>
          </div>

          <div class="flex items-center gap-1.5 shrink-0 text-2xs font-mono text-muted-foreground">
            <span v-if="item.id && item.id !== item.label" class="max-w-28 truncate">
              {{ item.id }}
            </span>
            <Check v-if="isCurrent(item)" class="size-3.5 text-foreground" />
          </div>
        </li>
      </ul>

      <!-- Custom Free-Text Option -->
      <div
        v-if="showCustomOption"
        :id="`${listId}-${filteredOptions.length}`"
        role="option"
        aria-selected="false"
        @click="selectCustomText"
        @mouseenter="highlightedIndex = filteredOptions.length"
        data-testid="combobox-custom-option"
        class="border-t border-border px-2.5 py-2 cursor-pointer flex items-center justify-between gap-2 text-sm"
        :class="highlightedIndex === filteredOptions.length ? 'bg-accent text-accent-foreground' : 'text-foreground'"
      >
        <div class="flex items-center gap-2 min-w-0">
          <PlusCircle class="size-3.5 text-muted-foreground shrink-0" />
          <span class="truncate">
            Use custom: <strong class="font-semibold">"{{ searchQuery }}"</strong>
          </span>
        </div>
        <span class="text-2xs text-muted-foreground shrink-0">
          {{ customNotice }}
        </span>
      </div>
    </div>
  </div>
</template>
