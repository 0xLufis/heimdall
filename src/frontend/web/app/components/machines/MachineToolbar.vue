<script setup lang="ts">
import { ref, computed, onMounted } from 'vue'
import { Search, RotateCcw, Factory, Layers, Cpu, Activity, Sliders, X, Check, Rows3 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { SegmentedControl, type ChoiceOption } from '~/components/ui/segmented-control'
import { ChipGroup } from '~/components/ui/chip'
import { Input } from '~/components/ui/input'
import { useOrganizationMachineTypes } from '~/composables/useOrganizationMachineTypes'
import { useAppI18n } from '~/composables/useAppI18n'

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

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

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

const viewOptions = computed<ChoiceOption<MachineView>[]>(() => [
  { value: 'table', label: t('machines.toolbar.views.table'), icon: Rows3 },
  { value: 'machines', label: t('machines.toolbar.views.machines'), icon: Factory },
  { value: 'lines', label: t('machines.toolbar.views.lines'), icon: Layers },
  { value: 'technologies', label: t('machines.toolbar.views.technologies'), icon: Cpu },
  { value: 'schematic', label: t('machines.toolbar.views.schematic'), icon: Activity }
])

const filterOptions = computed<ChoiceOption<string>[]>(() => [
  { value: 'active_floor', label: t('machines.toolbar.filter.active_floor') },
  { value: 'all', label: t('machines.toolbar.filter.all') },
  { value: 'maintenance', label: t('machines.toolbar.filter.maintenance') },
  { value: 'decommissioned', label: t('machines.toolbar.filter.decommissioned') }
])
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
          :placeholder="t('machines.toolbar.searchPlaceholder')"
          :aria-label="t('machines.toolbar.searchLabel')"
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
            :aria-label="t('machines.toolbar.view')"
            compact-on-phone
            class="w-max"
            @update:model-value="emit('update:activeView', $event)"
          />
        </div>

        <Button
          variant="outline"
          size="sm"
          @click="showTypeFilterModal = true"
          class="h-9 px-2.5 text-xs text-muted-foreground hover:text-foreground cursor-pointer flex items-center gap-1"
          :title="t('machines.toolbar.inUseTypesTitle')"
        >
          <Sliders class="w-3.5 h-3.5" />
          <span class="hidden md:inline">{{ t('machines.toolbar.inUseTypes') }}</span>
        </Button>

        <Button
          variant="outline"
          size="sm"
          @click="emit('reset')"
          class="h-9 px-2.5 text-xs text-muted-foreground hover:text-foreground"
          :title="t('machines.toolbar.resetFilters')"
          :aria-label="t('machines.toolbar.resetFilters')"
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
        :aria-label="t('machines.toolbar.lifecycleFilter')"
        @update:model-value="emit('update:statusFilter', $event)"
      />

      <span class="text-xs text-muted-foreground tabular-nums shrink-0">{{ t('machines.toolbar.stationCount', { count: totalCount }) }}</span>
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
            <h3 class="text-sm font-bold">{{ t('machines.toolbar.typesTitle') }}</h3>
          </div>
          <button type="button" :aria-label="t('common.actions.close')" @click="showTypeFilterModal = false" class="text-muted-foreground hover:text-foreground cursor-pointer">
            <X class="w-4 h-4" />
          </button>
        </div>

        <p class="text-xs text-muted-foreground">
          {{ t('machines.toolbar.typesHint') }}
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
          <Button size="sm" @click="showTypeFilterModal = false">{{ t('machines.toolbar.done') }}</Button>
        </div>
      </div>
    </div>
  </div>
</template>
