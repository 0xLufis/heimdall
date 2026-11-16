<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { Search, RotateCcw, Factory, Layers, Cpu, Activity, Sliders, X, Check } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { SegmentedControl, type ChoiceOption } from '~/components/ui/segmented-control'
import { ChipGroup } from '~/components/ui/chip'
import { Input } from '~/components/ui/input'
import { useOrganizationMachineTypes } from '~/composables/useOrganizationMachineTypes'
import { Rows3 } from 'lucide-vue-next'

/** `table` (default): sortable rows grouped by line; `machines`: the card grid. */
export type MachineView = 'table' | 'machines' | 'lines' | 'technologies' | 'schematic'

defineProps<{
  searchQuery: string
  activeView: MachineView
  statusFilter: string
  totalCount: number
}>()

const emit = defineEmits<{
  'update:searchQuery': [value: string]
  'update:activeView': [value: MachineView]
  'update:statusFilter': [value: string]
  'reset': []
}>()

const {
  allCategories,
  fetchOrganizationTypes,
  toggleCategory,
  isCategoryEnabled
} = useOrganizationMachineTypes()

const showTypeFilterModal = ref(false)

onMounted(() => {
  fetchOrganizationTypes()
})


const viewOptions: ChoiceOption<MachineView>[] = [
  { value: 'table', label: 'Table', icon: Rows3 },
  { value: 'machines', label: 'Cards', icon: Factory },
  { value: 'lines', label: 'Lines', icon: Layers },
  { value: 'technologies', label: 'Technologies', icon: Cpu },
  { value: 'schematic', label: 'Schematic', icon: Activity },
]

const filterOptions: ChoiceOption<string>[] = [
  { value: 'active_floor', label: 'Active Floor' },
  { value: 'all', label: 'All Stations' },
  { value: 'maintenance', label: 'In Maintenance' },
  { value: 'decommissioned', label: 'Decommissioned' }
]
</script>

<template>
  <div class="space-y-4">
    <!-- Top Bar: Search, View Switcher, Reset -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3">
      <!-- Search Input -->
      <div class="relative flex-1 max-w-md">
        <Search class="absolute left-3 top-2.5 w-4 h-4 text-muted-foreground" />
        <Input
          :model-value="searchQuery"
          @update:model-value="emit('update:searchQuery', $event as string)"
          placeholder="Filter by station, identifier, line or controller"
          aria-label="Filter machines"
          class="pl-9 text-sm h-9 bg-card border-border"
        />
      </div>

      <!-- View Switcher & Action Controls -->
      <div class="flex items-center gap-2 min-w-0 max-sm:flex-wrap">
        <!-- Scrolls sideways inside its own box when the five views do not fit (phones). -->
        <div class="overflow-x-auto max-w-full max-sm:basis-full">
          <SegmentedControl
            :model-value="activeView"
            :options="viewOptions"
            aria-label="View"
            class="w-max"
            @update:model-value="emit('update:activeView', $event)"
          />
        </div>

        <Button
          variant="outline"
          size="sm"
          @click="showTypeFilterModal = true"
          class="h-9 px-2.5 text-xs text-muted-foreground hover:text-foreground cursor-pointer flex items-center gap-1"
          title="Configure In-Use Machine Types & Technologies"
        >
          <Sliders class="w-3.5 h-3.5" />
          <span class="hidden md:inline">In-Use Types</span>
        </Button>

        <Button
          variant="outline"
          size="sm"
          @click="emit('reset')"
          class="h-9 px-2.5 text-xs text-muted-foreground hover:text-foreground"
          title="Reset filters"
        >
          <RotateCcw class="w-3.5 h-3.5" />
        </Button>
      </div>
    </div>

    <!-- Status Filter Pills -->
    <div class="flex flex-wrap items-center justify-between gap-2">
      <ChipGroup
        :model-value="statusFilter"
        :options="filterOptions"
        aria-label="Lifecycle filter"
        @update:model-value="emit('update:statusFilter', $event)"
      />

      <span class="text-xs text-muted-foreground tabular-nums shrink-0">{{ totalCount }} {{ totalCount === 1 ? 'station' : 'stations' }}</span>
    </div>

    <!-- Modal: Configure In-Use Machine Types & Technologies -->
    <div
      v-if="showTypeFilterModal"
      class="fixed inset-0 z-50 bg-black/60 backdrop-blur-xs flex items-center justify-center p-4"
    >
      <div class="bg-card text-card-foreground border rounded-lg shadow-xl w-full max-w-md p-5 space-y-4">
        <div class="flex items-center justify-between pb-2 border-b">
          <div class="flex items-center gap-2">
            <Sliders class="w-4 h-4 text-primary" />
            <h3 class="text-sm font-bold">Plant Floor Machine Types</h3>
          </div>
          <button @click="showTypeFilterModal = false" class="text-muted-foreground hover:text-foreground cursor-pointer">
            <X class="w-4 h-4" />
          </button>
        </div>

        <p class="text-xs text-muted-foreground">
          Toggle machine types and technologies active on your manufacturing floor. Disabled types will be hidden from technology hierarchies and filter menus.
        </p>

        <div class="grid grid-cols-2 gap-2 pt-1 max-h-60 overflow-y-auto">
          <button
            v-for="cat in allCategories"
            :key="cat"
            type="button"
            @click="toggleCategory(cat)"
            class="flex items-center justify-between p-2 rounded-lg border text-xs transition-colors cursor-pointer"
            :class="isCategoryEnabled(cat)
              ? 'bg-primary/10 border-primary/40 text-foreground font-medium'
              : 'bg-muted/30 border-border text-muted-foreground hover:bg-muted/50'"
          >
            <span>{{ cat }}</span>
            <div
              class="w-4 h-4 rounded flex items-center justify-center border text-2xs"
              :class="isCategoryEnabled(cat) ? 'bg-primary text-primary-foreground border-primary' : 'border-border bg-background'"
            >
              <Check v-if="isCategoryEnabled(cat)" class="w-3 h-3 stroke-[3]" />
            </div>
          </button>
        </div>

        <div class="flex justify-end pt-2 border-t">
          <Button size="sm" @click="showTypeFilterModal = false">Done</Button>
        </div>
      </div>
    </div>
  </div>
</template>
