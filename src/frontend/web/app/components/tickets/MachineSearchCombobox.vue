<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { ref, computed, watch, onMounted, onUnmounted } from 'vue'
import { Search, Cpu, X, Check, ChevronsUpDown } from 'lucide-vue-next'

export interface FoundMachine {
  id: string
  name: string
  displayName?: string
  organizationId?: string
  customIdentifier?: string
  controllers?: Array<{
    id: string
    hostname: string
    name?: string
  }>
}

const props = withDefaults(defineProps<{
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
  placeholder: 'Type machine ID or search from found machines...',
  disabled: false
})

const emit = defineEmits<{
  (e: 'update:modelValue', val: string): void
  (e: 'update:stationName', name: string): void
  (e: 'select', machine: FoundMachine): void
}>()

const isOpen = ref(false)
const highlightedIndex = ref(-1)
const rootRef = ref<HTMLElement | null>(null)
const machines = ref<FoundMachine[]>([])
const loading = ref(false)

// Set when the machine list could not be loaded: the dropdown says so (free text still works). The
// component used to show six invented machines instead, which could be picked into a ticket.
const loadError = ref(false)

async function loadMachines() {
  if (machines.value.length > 0) return
  loading.value = true
  loadError.value = false
  try {
    const data = await apiV1('Machine')
    machines.value = Array.isArray(data) ? data : []
  } catch (err) {
    console.warn('[MachineSearchCombobox] machine list unavailable:', err)
    machines.value = []
    loadError.value = true
  } finally {
    loading.value = false
  }
}

onMounted(() => {
  loadMachines()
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
  isOpen.value = true
  highlightedIndex.value = 0
}

const filteredMachines = computed(() => {
  const query = (searchQuery.value || '').trim().toLowerCase()
  if (!query) {
    return machines.value.slice(0, 8)
  }
  return machines.value
    .filter((m) => {
      const matchName = m.name?.toLowerCase().includes(query)
      const matchDisplay = m.displayName?.toLowerCase().includes(query)
      const matchCustom = m.customIdentifier?.toLowerCase().includes(query)
      const matchOrg = m.organizationId?.toLowerCase().includes(query)
      const matchCtrl = m.controllers?.some(c => c.hostname?.toLowerCase().includes(query))
      return matchName || matchDisplay || matchCustom || matchOrg || matchCtrl
    })
    .slice(0, 10)
})

function selectMachine(machine: FoundMachine) {
  const identifier = machine.customIdentifier || machine.name || machine.id
  const name = machine.displayName || machine.name || identifier
  searchQuery.value = identifier
  isEditing.value = false
  emit('update:modelValue', identifier)
  emit('update:stationName', name)
  emit('select', machine)
  isOpen.value = false
}

function selectCustomText() {
  const customStr = (searchQuery.value || '').trim()
  if (customStr) {
    emit('update:modelValue', customStr)
    emit('update:stationName', customStr)
  }
  isEditing.value = false
  isOpen.value = false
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
      selectCustomText()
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

function clear() {
  searchQuery.value = ''
  isEditing.value = false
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
        :value="isEditing ? searchQuery : (modelValue || '')"
        type="text"
        :aria-invalid="invalid ? 'true' : undefined"
        :aria-describedby="describedBy"
        :placeholder="placeholder"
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
          aria-label="Clear the station"
        >
          <X class="h-3 w-3" />
        </button>

        <button
          type="button"
          @click="isOpen = !isOpen; if (isOpen) loadMachines()"
          class="p-1 rounded-md text-muted-foreground hover:text-foreground transition-colors cursor-pointer"
          tabindex="-1"
          :aria-label="isOpen ? 'Close the station list' : 'Open the station list'"
        >
          <ChevronsUpDown class="h-3.5 w-3.5" />
        </button>
      </div>
    </div>

    <!-- Floating Dropdown -->
    <div
      v-if="isOpen"
      class="absolute z-50 left-0 right-0 mt-1.5 bg-card border border-border rounded-lg shadow-2xl overflow-hidden max-h-64 overflow-y-auto animate-in fade-in zoom-in-95 duration-150"
    >
      <div class="p-2 border-b border-border flex items-center justify-between text-xs font-medium text-muted-foreground bg-muted/30">
        <span>Found Machines & Stations</span>
        <span v-if="filteredMachines.length > 0" class="text-indigo-600 dark:text-indigo-400 font-mono">
          {{ filteredMachines.length }} matches
        </span>
      </div>

      <div v-if="filteredMachines.length === 0" class="p-3 text-center text-xs text-muted-foreground space-y-1">
        <p v-if="loadError" data-testid="machine-list-error">The machine list could not be loaded.</p>
        <p v-else-if="machines.length === 0 && !loading">No machines are registered.</p>
        <p v-else>No matching registered machines.</p>
        <p class="text-2xs text-muted-foreground">Press Enter or click below to use free-text.</p>
        <button
          type="button"
          @click="selectCustomText"
          class="mt-1 px-3 py-1 bg-indigo-500/15 hover:bg-indigo-500/25 text-indigo-700 dark:text-indigo-300 rounded-lg text-xs font-semibold cursor-pointer"
        >
          Use "{{ searchQuery }}"
        </button>
      </div>

      <ul v-else class="p-1 space-y-0.5">
        <li
          v-for="(machine, idx) in filteredMachines"
          :key="machine.id || machine.name"
          @click="selectMachine(machine)"
          @mouseenter="highlightedIndex = idx"
          class="px-3 py-2 rounded-lg text-xs flex items-center justify-between cursor-pointer transition-colors"
          :class="[
            highlightedIndex === idx ? 'bg-indigo-500/15 text-indigo-700 dark:text-indigo-200' : 'hover:bg-muted/60 text-foreground',
            (modelValue && (machine.customIdentifier === modelValue || machine.name === modelValue)) ? 'border border-indigo-500/30 font-semibold' : ''
          ]"
        >
          <div class="flex items-center gap-2.5 min-w-0 flex-1 pr-2">
            <Cpu class="h-3.5 w-3.5 shrink-0 text-muted-foreground" />
            <div class="min-w-0 flex-1">
              <div class="flex items-center gap-2">
                <span class="font-bold text-foreground truncate">
                  {{ machine.customIdentifier || machine.name }}
                </span>
                <span v-if="machine.organizationId" class="px-1.5 py-0.5 text-2xs font-semibold rounded bg-muted text-muted-foreground">
                  {{ machine.organizationId }}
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
            <Check v-if="modelValue && (machine.customIdentifier === modelValue || machine.name === modelValue)" class="h-3.5 w-3.5 text-indigo-600 dark:text-indigo-400" />
          </div>
        </li>
      </ul>
    </div>
  </div>
</template>
