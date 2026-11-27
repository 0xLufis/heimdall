<script setup lang="ts">
import { onReconnectRefresh } from '~/composables/useConnectivity'
/**
 * The machine directory: /dashboard/machines.
 *
 * Views (`?view=`): table (default: rows grouped by line, sortable, live figures), cards, lines,
 * technologies, schematic. Every station opens on its own page (`/dashboard/machines/<id>`); the
 * slide-out is a quick view for triage and always links to that page.
 *
 * Query: `?search=` (alias `?query=`) filters the directory. The links that used to open a station
 * inside this page (`?id=`, `?tree=`, `?decommission=`) are redirected to the station's page.
 */
import { apiV1 } from '~/utils/apiV1'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { ref, computed, onMounted, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Factory, RefreshCw } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import PageHeader from '~/components/common/PageHeader.vue'
import MachineToolbar, { type MachineView } from '~/components/machines/MachineToolbar.vue'
import MachineTable from '~/components/machines/MachineTable.vue'
import MachineCardGrid from '~/components/machines/MachineCardGrid.vue'
import MachineLineHierarchy from '~/components/machines/MachineLineHierarchy.vue'
import StationPhysicalView from '~/components/inventory/StationPhysicalView.vue'
import StationDetailWorkbench from '~/components/machines/StationDetailWorkbench.vue'
import { useGlobalContextMenu } from '~/composables/useGlobalContextMenu'
import { resolvePreferredTechnician } from '~/utils/technicianInheritance'
import { useOrganizationMachineTypes } from '~/composables/useOrganizationMachineTypes'
import { parseMachinesQuery, filterMachineDirectory, machinesRedirect, queryText } from '~/utils/deepLinkQueries'
import { controllerPath, machinePath } from '~/utils/entityLinks'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import ListEmptyState from '~/components/common/ListEmptyState.vue'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

definePageMeta({
  layout: 'shadcn-dashboard'
})

const route = useRoute()
const router = useRouter()
const { openContextMenu } = useGlobalContextMenu()

// View & Filter States
const VIEWS: readonly MachineView[] = ['table', 'machines', 'lines', 'technologies', 'schematic']
const activeView = computed<MachineView>({
  get() {
    const view = queryText(route.query.view) as MachineView
    return VIEWS.includes(view) ? view : 'table'
  },
  set(view) {
    const query = { ...route.query }
    if (view === 'table') delete query.view
    else query.view = view
    router.replace({ query })
  }
})
const statusFilter = ref<string>('active_floor')
const searchQuery = ref<string>('')
const loading = ref<boolean>(false)

// Data states
const machines = ref<any[]>([])
const lineKpis = ref<Record<string, any>>({})
const machinesLoaded = ref(false)

// Quick view (slide-out): opened from a row or card, never from the URL.
const isWorkbenchOpen = ref(false)
const workbenchStation = ref<any>(null)
const workbenchTab = ref<'tree' | '3d-twin' | 'diagnostics' | 'lifecycle'>('tree')
const selectedSchematicStationId = ref<string>('')

const currentSchematicStation = computed(() => {
  if (selectedSchematicStationId.value) {
    const found = filteredMachines.value.find(m => m.id === selectedSchematicStationId.value)
    if (found) return found
  }
  return filteredMachines.value[0] || null
})

const quickView = (machine: any, tab: typeof workbenchTab.value = 'diagnostics') => {
  workbenchStation.value = machine
  workbenchTab.value = tab
  isWorkbenchOpen.value = true
}

/** A station opens on its own page. */
const openStation = (machine: any) => { if (machine?.id) router.push(machinePath(machine.id)) }
const openTreeForStation = (stationId: string) => { if (stationId) router.push(machinePath(stationId, 'hardware')) }
const open3dForStation = (m: any) => { if (m?.id) router.push(machinePath(m.id, 'twin')) }
const openDecommission = (m: any) => { if (m?.id) router.push(machinePath(m.id, 'lifecycle')) }
/** A controller chip opens that controller's page. */
const openController = (ctrl: any) => { if (ctrl?.id) router.push(controllerPath(ctrl.id)) }

// A controller node of the schematic opens the controller, a part node the station's hardware.
const handleSchematicComponentSelect = (node: any) => {
  if (node?.controllerId) router.push(controllerPath(node.controllerId))
  else if (currentSchematicStation.value) openTreeForStation(currentSchematicStation.value.id)
}

const handleMachineContextMenu = (m: any, e: MouseEvent) => {
  const pref = resolvePreferredTechnician(m.id, m.machineType, m.groupId, [], [])
  openContextMenu(e, {
    entityType: 'machine',
    entityId: m.id,
    entityName: m.displayName || m.name || m.customIdentifier,
    handle: m.pinnedObjectHandle || undefined,
    machineId: m.id,
    machineName: m.name || m.customIdentifier,
    controllerId: m.controllers?.[0]?.id,
    controllerHostname: m.controllers?.[0]?.hostname,
    ownerTeam: m.responsibleTeams?.[0] ? { name: m.responsibleTeams[0].name } : undefined,
    ownerPerson: (m as any).preferredTechnicianName ? { name: (m as any).preferredTechnicianName } : (pref?.technicianName ? { name: pref.technicianName } : undefined)
  })
}

// Fetch real backend data
const fetchData = async () => {
  loading.value = true
  try {
    const [machRes, kpiRes] = await Promise.allSettled([
      // Decommissioned stations are part of this page (status filter), so ask for them explicitly.
      $fetch<any[]>('/api/machines', { query: { includeDecommissioned: true } }),
      apiV1<any[]>('Analytics/kpis').catch(() => [])
    ])

    machines.value = machRes.status === 'fulfilled' && Array.isArray(machRes.value) ? machRes.value : []
    machinesLoaded.value = true

    // Keep an open quick view pointing at the fresh record.
    const openId = workbenchStation.value?.id
    const fresh = openId ? machines.value.find(m => m.id === openId) : null
    if (fresh && isWorkbenchOpen.value) workbenchStation.value = fresh

    if (kpiRes.status === 'fulfilled' && Array.isArray(kpiRes.value)) {
      const map: Record<string, any> = {}
      for (const k of kpiRes.value) {
        map[k.lineName] = k
        map[k.lineId] = k
      }
      lineKpis.value = map
    }
  } finally {
    loading.value = false
  }
}

const { isMachineTypeVisible } = useOrganizationMachineTypes()

// ── Deep links ───────────────────────────────────────────────────────────────
const deepLink = computed(() => parseMachinesQuery(route.query))

// Links that opened a station inside this page go to the station's own page now.
watch(() => machinesRedirect(route.query), (target) => {
  if (target) router.replace(target)
}, { immediate: true })

// Filtered machines: status tab, organization machine types and text search.
const filteredMachines = computed(() => filterMachineDirectory(machines.value, {
  statusFilter: statusFilter.value,
  search: searchQuery.value,
  isTypeVisible: isMachineTypeVisible
}))

/** Removes consumed deep-link parameters so the same link can be followed again later. */
const dropQuery = (...keys: string[]) => {
  if (!keys.some(key => route.query[key] != null)) return
  const query = { ...route.query }
  for (const key of keys) delete query[key]
  router.replace({ query })
}

// Text a deep link put into the search box (taken out again when the link no longer carries it).
let linkedSearch = ''

const resetFilters = () => {
  searchQuery.value = ''
  linkedSearch = ''
  statusFilter.value = 'active_floor'
  dropQuery('search', 'query', 'view')
  fetchData()
}

watch(() => deepLink.value.search, (search) => {
  if (search) {
    searchQuery.value = search
    linkedSearch = search
  } else if (linkedSearch && searchQuery.value === linkedSearch) {
    searchQuery.value = ''
    linkedSearch = ''
  }
}, { immediate: true })

onMounted(() => {
  fetchData()
})
onReconnectRefresh(() => fetchData())
</script>

<template>
  <div class="space-y-5 pb-12">
    <PageHeader :title="t('machines.directory.title')" :subtitle="t('machines.directory.subtitle')" :icon="Factory">
      <template #actions>
        <Button
          variant="outline"
          size="sm"
          @click="fetchData"
          :disabled="loading"
          class="h-8 text-xs gap-1.5"
        >
          <RefreshCw class="w-3.5 h-3.5" :class="{ 'animate-spin': loading }" />
          <span>{{ t('common.actions.refresh') }}</span>
        </Button>
      </template>
    </PageHeader>

    <!-- Toolbar: Search, View Switch, Filters -->
    <MachineToolbar
      v-model:search-query="searchQuery"
      v-model:active-view="activeView"
      v-model:status-filter="statusFilter"
      :total-count="filteredMachines.length"
      @reset="resetFilters"
    />

    <!-- Until the first load settles (and in the server render) every view shows the table skeleton -->
    <SkeletonTable v-if="!machinesLoaded" />

    <!-- No station at all (a new organisation, or no organisation): the next step instead of a filter message -->
    <ListEmptyState
      v-else-if="machines.length === 0"
      :noun="t('machines.directory.emptyNoun')"
      :icon="Factory"
      :next-step="t('machines.directory.emptyNextStep')"
    >
      <Button as-child size="sm" class="h-8 text-xs"><NuxtLink to="/dashboard/map">{{ t('machines.directory.openPlantMap') }}</NuxtLink></Button>
      <Button as-child size="sm" variant="outline" class="h-8 text-xs"><NuxtLink to="/dashboard/clients">{{ t('machines.directory.clientPcs') }}</NuxtLink></Button>
    </ListEmptyState>

    <!-- View: table grouped by line (default) -->
    <MachineTable
      v-else-if="activeView === 'table'"
      :machines="filteredMachines"
      @quick-view="quickView($event)"
      @context-menu="handleMachineContextMenu"
    />

    <!-- View: Stations Card Grid -->
    <MachineCardGrid
      v-else-if="activeView === 'machines'"
      :machines="filteredMachines"
      :loading="loading"
      @open="openStation"
      @open3d="open3dForStation"
      @open-tree="openTreeForStation"
      @open-quick-view="openController"
      @open-decommission="openDecommission"
      @context-menu="handleMachineContextMenu"
    />

    <!-- View: Line or Technology Hierarchy -->
    <MachineLineHierarchy
      v-else-if="activeView === 'lines' || activeView === 'technologies'"
      :machines="filteredMachines"
      :mode="activeView === 'lines' ? 'lines' : 'technologies'"
      :line-kpis="lineKpis"
      @open="openStation"
      @open3d="open3dForStation"
      @open-tree="openTreeForStation"
      @open-quick-view="openController"
      @open-decommission="openDecommission"
      @context-menu="handleMachineContextMenu"
    />

    <!-- View: Physical Station Schematic Topology -->
    <div v-else-if="activeView === 'schematic'" class="space-y-4">
      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3 p-3 rounded-lg bg-card border border-border">
        <div class="flex items-center gap-2.5 min-w-0">
          <span class="text-xs text-muted-foreground shrink-0">{{ t('machines.directory.station') }}</span>
          <SearchableSelect
            v-model="selectedSchematicStationId"
            :aria-label="t('machines.directory.station')"
            :options="filteredMachines.map(m => ({ id: m.id, label: m.displayName || m.name, sublabel: m.lineGroupName || m.groupId || t('machines.directory.unassigned') }))"
            size="sm"
          />
        </div>
        <NuxtLink v-if="currentSchematicStation" :to="machinePath(currentSchematicStation.id, 'twin')" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground shrink-0">
          {{ t('machines.directory.openStationPage') }}
        </NuxtLink>
      </div>

      <div v-if="!currentSchematicStation" class="text-center py-12 border border-dashed border-border rounded-lg">
        <p class="text-sm text-muted-foreground">{{ t('machines.directory.noMatch') }}</p>
      </div>
      <StationPhysicalView
        v-else
        :station-id="currentSchematicStation.id"
        :station-name="currentSchematicStation.displayName || currentSchematicStation.name"
        @select-component="handleSchematicComponentSelect"
      />
    </div>

    <!-- Quick view (triage without leaving the list); links to the station's page -->
    <StationDetailWorkbench
      :open="isWorkbenchOpen"
      :machine="workbenchStation"
      :initial-tab="workbenchTab"
      @update:open="isWorkbenchOpen = $event"
      @refresh="fetchData"
    />
  </div>
</template>
