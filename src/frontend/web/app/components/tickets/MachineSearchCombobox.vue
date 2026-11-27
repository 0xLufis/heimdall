<script setup lang="ts">
import { useAppI18n } from '~/composables/useAppI18n'
/**
 * Station picker of the ticket forms. The value (`v-model`) is the station's machine id, the only thing the
 * backend stores (`machineId`); the input shows the station's identifier and `stationName` carries its display
 * name. A value that is not the id of a listed station (a link's `?stationId=` with a custom identifier or
 * floor-plan handle, a scanned QR code, typed text) is resolved against the station list (`findStationByRef`):
 * one match selects that station (`update:modelValue` with its id, then `select`), none or several clear the value
 * and say so under the input. Free text never becomes a station.
 */
import { apiV1 } from '~/utils/apiV1'
import { ref, computed, watch, onMounted, onUnmounted, useId } from 'vue'
import { Search, Cpu, X, Check, ChevronsUpDown } from 'lucide-vue-next'
import { findStationByRef } from '~/utils/deepLinkQueries'
import { enumLabel } from '~/utils/enumLabels'

export interface FoundMachine {
  id: string
  name: string
  displayName?: string
  organizationId?: string
  customIdentifier?: string
  pinnedObjectHandle?: string
  machineType?: string
  groupId?: string
  lineGroupId?: string | null
  lineGroupName?: string | null
  subLineGroupId?: string | null
  subLineGroupName?: string | null
  controllers?: Array<{
    id: string
    hostname: string
    name?: string
  }>
}

const props = withDefaults(defineProps<{
  /** The selected station's machine id, or a reference to resolve (see the component comment). */
  modelValue?: string
  stationName?: string
  placeholder?: string
  disabled?: boolean
  /** Id of the text input, so a page `<label for>` names it. */
  inputId?: string
  /** Marks the input `aria-invalid` (the page shows the error text under it). */
  invalid?: boolean
  /** Id of the element holding the error text (`aria-describedby`). */
  describedBy?: string
}>(), {
  modelValue: '',
  stationName: '',
  placeholder: undefined,
  disabled: false
})

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const emit = defineEmits<{
  (e: 'update:modelValue', val: string): void
  (e: 'update:stationName', name: string): void
  (e: 'select', machine: FoundMachine): void
}>()

const isOpen = ref(false)
const listId = `station-list-${useId()}`
const highlightedIndex = ref(-1)
const rootRef = ref<HTMLElement | null>(null)
const machines = ref<FoundMachine[]>([])
const loading = ref(false)
const loaded = ref(false)

// Set when the machine list could not be loaded: the dropdown says so. The component used to show six invented
// machines instead, which could be picked into a ticket.
const loadError = ref(false)
/** Why the last reference or typed text selected no station (shown under the input), or null. */
const unmatched = ref<string | null>(null)

/** The text shown for a station: its identifier, as on the floor and its QR label. */
const identifierOf = (m: FoundMachine): string => m.customIdentifier || m.name || m.id

let loadPromise: Promise<void> | null = null
function loadMachines(): Promise<void> {
  if (loaded.value) return Promise.resolve()
  if (loadPromise) return loadPromise
  loading.value = true
  loadError.value = false
  loadPromise = (async () => {
    try {
      const data = await apiV1('Machine')
      machines.value = Array.isArray(data) ? data : []
      loaded.value = true
    } catch (err) {
      console.warn('[MachineSearchCombobox] machine list unavailable:', err)
      machines.value = []
      loadError.value = true
    } finally {
      loading.value = false
      loadPromise = null
    }
  })()
  return loadPromise
}

/** The listed station whose id is the current value, if any. */
const selected = computed(() => (props.modelValue ? machines.value.find(m => m.id === props.modelValue) ?? null : null))

/**
 * Turns a value that is not a listed station's id into one (or clears it). Runs when the value changes and when
 * the list arrives; a value that already is a listed id is left alone, so the emitted id does not loop.
 */
async function resolveValue(value: string) {
  // An empty value keeps the note: it is what a refused reference leaves behind (cleared on the next pick).
  if (!value) return
  await loadMachines()
  if (value !== props.modelValue) return // changed meanwhile
  const listed = machines.value.find(m => m.id === value)
  if (listed) {
    unmatched.value = null
    // A value the page set itself (a link's `?stationId=<machine id>`) comes without the name and context: fill them.
    if (!props.stationName) {
      emit('update:stationName', listed.displayName || listed.name || identifierOf(listed))
      emit('select', listed)
    }
    return
  }
  const match = findStationByRef(machines.value, value)
  if (match) {
    selectMachine(match)
    return
  }
  // Fail closed: an unverified reference is no station. Only when the list itself failed is an id-shaped value
  // kept (the station page links with its machine id; the backend refuses an unknown one).
  if (loadError.value && GUID.test(value)) return
  unmatched.value = loadError.value
    ? t('tickets.machineSearch.listFailedUnchecked', { value })
    : t('tickets.machineSearch.unknown', { value })
  emit('update:modelValue', '')
  emit('update:stationName', '')
}

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

watch(() => props.modelValue, (value) => {
  if (!isEditing.value) searchQuery.value = selected.value ? identifierOf(selected.value) : ''
  void resolveValue(value || '')
})

onMounted(() => {
  void loadMachines().then(() => {
    if (!isEditing.value && selected.value) searchQuery.value = identifierOf(selected.value)
  })
  void resolveValue(props.modelValue || '')
  if (typeof window !== 'undefined') {
    window.addEventListener('click', handleClickOutside)
  }
})

onUnmounted(() => {
  if (typeof window !== 'undefined') {
    window.removeEventListener('click', handleClickOutside)
  }
})

/** The input's text when the user is not typing: the selected station's identifier. */
const shownText = computed(() => (selected.value ? identifierOf(selected.value) : ''))

function handleClickOutside(event: MouseEvent) {
  if (rootRef.value && event.target instanceof Node && !rootRef.value.contains(event.target)) {
    isOpen.value = false
    isEditing.value = false
    searchQuery.value = shownText.value
  }
}

const searchQuery = ref('')
const isEditing = ref(false)

function handleInput(e: Event) {
  const val = (e.target as HTMLInputElement).value
  searchQuery.value = val
  isEditing.value = true
  isOpen.value = true
  highlightedIndex.value = 0
}

const filteredMachines = computed(() => {
  const query = (searchQuery.value || '').trim().toLowerCase()
  if (!query || (!isEditing.value && selected.value)) {
    return machines.value.slice(0, 8)
  }
  return machines.value
    .filter((m) => {
      const matchName = m.name?.toLowerCase().includes(query)
      const matchDisplay = m.displayName?.toLowerCase().includes(query)
      const matchCustom = m.customIdentifier?.toLowerCase().includes(query)
      const matchType = m.machineType?.toLowerCase().includes(query)
      const matchCtrl = m.controllers?.some(c => c.hostname?.toLowerCase().includes(query))
      return matchName || matchDisplay || matchCustom || matchType || matchCtrl
    })
    .slice(0, 10)
})

function selectMachine(machine: FoundMachine) {
  const identifier = identifierOf(machine)
  const name = machine.displayName || machine.name || identifier
  searchQuery.value = identifier
  isEditing.value = false
  unmatched.value = null
  emit('update:modelValue', machine.id)
  emit('update:stationName', name)
  emit('select', machine)
  isOpen.value = false
}

/** Typed text without a picked row: selects the one station it names exactly, else says none matches. */
function selectTypedText() {
  const typed = (searchQuery.value || '').trim()
  isEditing.value = false
  isOpen.value = false
  if (!typed) return
  const match = findStationByRef(machines.value, typed)
  if (match) {
    selectMachine(match)
    return
  }
  unmatched.value = t('tickets.machineSearch.unknown', { value: typed })
  searchQuery.value = shownText.value
}

function onKeyDown(e: KeyboardEvent) {
  if (!isOpen.value) {
    if (e.key === 'ArrowDown' || e.key === 'Enter') {
      isOpen.value = true
      e.preventDefault()
    }
    return
  }

  if (e.key === 'ArrowDown') {
    e.preventDefault()
    if (highlightedIndex.value < filteredMachines.value.length - 1) {
      highlightedIndex.value++
    }
  } else if (e.key === 'ArrowUp') {
    e.preventDefault()
    if (highlightedIndex.value > 0) {
      highlightedIndex.value--
    }
  } else if (e.key === 'Enter') {
    e.preventDefault()
    const highlighted = highlightedIndex.value >= 0 ? filteredMachines.value[highlightedIndex.value] : undefined
    const firstMachine = filteredMachines.value[0]
    if (highlighted) {
      selectMachine(highlighted)
    } else if (firstMachine) {
      selectMachine(firstMachine)
    } else if (searchQuery.value.trim()) {
      selectTypedText()
    } else {
      isOpen.value = false
      isEditing.value = false
    }
  } else if (e.key === 'Escape') {
    isOpen.value = false
    isEditing.value = false
    searchQuery.value = shownText.value
  }
}

function clear() {
  searchQuery.value = ''
  isEditing.value = false
  unmatched.value = null
  emit('update:modelValue', '')
  emit('update:stationName', '')
}
</script>

<template>
  <div ref="rootRef" class="relative w-full">
    <div class="relative flex items-center">
      <Search class="absolute left-3 h-3.5 w-3.5 text-muted-foreground pointer-events-none" />

      <input
        :id="inputId"
        :value="isEditing ? searchQuery : shownText"
        type="text"
        role="combobox"
        :aria-expanded="isOpen"
        :aria-controls="isOpen ? listId : undefined"
        aria-autocomplete="list"
        :aria-invalid="invalid ? 'true' : undefined"
        :aria-describedby="describedBy"
        :placeholder="placeholder ?? t('tickets.machineSearch.placeholder')"
        :disabled="disabled"
        @input="handleInput"
        @focus="isOpen = true; loadMachines()"
        @keydown="onKeyDown"
        class="w-full bg-background border border-input rounded-lg pl-9 pr-14 py-2 text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:border-indigo-500 focus:ring-1 focus:ring-indigo-500 disabled:opacity-50 transition-colors aria-invalid:border-destructive"
      />

      <div class="absolute right-2 flex items-center gap-1">
        <button
          v-if="modelValue"
          type="button"
          @click="clear"
          class="p-1 rounded-md text-muted-foreground hover:text-foreground hover:bg-muted/60 transition-colors cursor-pointer"
          tabindex="-1"
          :aria-label="t('tickets.machineSearch.clear')"
        >
          <X class="h-3 w-3" />
        </button>

        <button
          type="button"
          @click="isOpen = !isOpen; if (isOpen) loadMachines()"
          class="p-1 rounded-md text-muted-foreground hover:text-foreground transition-colors cursor-pointer"
          tabindex="-1"
          :aria-label="isOpen ? t('tickets.machineSearch.closeList') : t('tickets.machineSearch.openList')"
        >
          <ChevronsUpDown class="h-3.5 w-3.5" />
        </button>
      </div>
    </div>

    <p v-if="unmatched && !modelValue" class="mt-1 text-xs text-amber-700 dark:text-amber-400" role="status" data-testid="machine-ref-unmatched">
      {{ unmatched }}
    </p>

    <!-- Floating Dropdown -->
    <div
      v-if="isOpen"
      class="absolute z-50 left-0 right-0 mt-1.5 bg-card border border-border rounded-lg shadow-2xl overflow-hidden max-h-64 overflow-y-auto animate-in fade-in zoom-in-95 duration-150"
    >
      <div class="p-2 border-b border-border flex items-center justify-between text-xs font-medium text-muted-foreground bg-muted/30">
        <span>{{ t('tickets.machineSearch.found') }}</span>
        <span v-if="filteredMachines.length > 0" class="text-indigo-600 dark:text-indigo-400 font-mono">
          {{ t('tickets.machineSearch.matches', { count: filteredMachines.length }) }}
        </span>
      </div>

      <div v-if="filteredMachines.length === 0" class="p-3 text-center text-xs text-muted-foreground space-y-1">
        <p v-if="loadError" data-testid="machine-list-error">{{ t('tickets.machineSearch.loadFailed') }}</p>
        <p v-else-if="machines.length === 0 && !loading">{{ t('tickets.machineSearch.none') }}</p>
        <p v-else>{{ t('tickets.machineSearch.noMatch') }}</p>
        <p class="text-2xs text-muted-foreground">{{ t('tickets.machineSearch.hint') }}</p>
      </div>

      <ul v-else :id="listId" role="listbox" :aria-label="t('tickets.machineSearch.listLabel')" class="p-1 space-y-0.5">
        <li
          v-for="(machine, idx) in filteredMachines"
          :key="machine.id || machine.name"
          role="option"
          :aria-selected="!!modelValue && machine.id === modelValue"
          @click="selectMachine(machine)"
          @mouseenter="highlightedIndex = idx"
          class="px-3 py-2 rounded-lg text-xs flex items-center justify-between cursor-pointer transition-colors"
          :class="[
            highlightedIndex === idx ? 'bg-indigo-500/15 text-indigo-700 dark:text-indigo-200' : 'hover:bg-muted/60 text-foreground',
            (modelValue && machine.id === modelValue) ? 'border border-indigo-500/30 font-semibold' : ''
          ]"
        >
          <div class="flex items-center gap-2.5 min-w-0 flex-1 pr-2">
            <Cpu class="h-3.5 w-3.5 shrink-0 text-muted-foreground" />
            <div class="min-w-0 flex-1">
              <div class="flex items-center gap-2">
                <span class="font-bold text-foreground truncate">
                  {{ machine.customIdentifier || machine.name }}
                </span>
                <span v-if="machine.machineType" class="px-1.5 py-0.5 text-2xs font-semibold rounded bg-muted text-muted-foreground">
                  {{ enumLabel(machine.machineType) }}
                </span>
              </div>
              <p v-if="machine.displayName && machine.displayName !== machine.name" class="text-2xs text-muted-foreground truncate">
                {{ machine.displayName }}
              </p>
            </div>
          </div>

          <div class="flex items-center gap-1.5 shrink-0 text-2xs font-mono text-muted-foreground">
            <span v-if="machine.controllers?.[0]?.hostname" class="text-indigo-600 dark:text-indigo-400 bg-indigo-500/10 px-1.5 py-0.5 rounded">
              {{ machine.controllers[0].hostname }}
            </span>
            <Check v-if="modelValue && machine.id === modelValue" class="h-3.5 w-3.5 text-indigo-600 dark:text-indigo-400" />
          </div>
        </li>
      </ul>
    </div>
  </div>
</template>
