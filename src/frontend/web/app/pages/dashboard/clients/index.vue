<script setup lang="ts">
import { toast } from 'vue-sonner'
import { fetchErrorMessage } from '~/utils/fetchError'
import { ref, computed, onMounted, watch } from 'vue'
import { AVAILABLE_FLOOR_PLANS, DEFAULT_FLOOR_PLAN, resolveFloorPlan, type FloorPlanOption } from '~/utils/floorPlans'
import { useRouter, useRoute } from 'vue-router'
import { Button } from '@/components/ui/button'
import {
  RefreshCw,
  Grid,
  X,
  Layers,
  Rows3,
  ChevronDown,
  // Aliased: a bare `Map` in the template is the built-in constructor, and rendering it throws.
  Map as MapIcon,
  MapPin,
  CheckCircle2,
  Monitor
} from 'lucide-vue-next'
import { Popover, PopoverTrigger, PopoverContent } from '@/components/ui/popover'
import { useControllers } from '~/composables/useControllers'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { useStations } from '~/composables/useStations'
import ControllerGrid from '~/components/controllers/ControllerGrid.vue'
import ControllerTable from '~/components/controllers/ControllerTable.vue'
import PageHeader from '~/components/common/PageHeader.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ChipGroup } from '~/components/ui/chip'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { useGlobalContextMenu } from '~/composables/useGlobalContextMenu'
import { controllerPath } from '~/utils/entityLinks'
import { controllerOnline } from '~/utils/stationStatus'
import ControllerTelemetryCard from '~/components/controllers/ControllerTelemetryCard.vue'
import ControllerCommandModal from '~/components/controllers/ControllerCommandModal.vue'
import RemoteQuickViewModal from '~/components/controllers/RemoteQuickViewModal.vue'
import InteractiveMapCanvas from '~/components/map/InteractiveMapCanvas.vue'
import MapPinningDialog from '~/components/dashboard/MapPinningDialog.vue'
import type { IndustrialController } from '~/types/domain'
import { queryText, clientsRedirect } from '~/utils/deepLinkQueries'
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const { controllers, isLoading, fetchControllers, updateControllerPin } = useControllers()
// Skeleton grid in the server render and until the first fleet load settles (none when cached).
const { showSkeleton, track: trackInitialLoad } = useInitialLoad(() => controllers.value.length > 0)
const { stations, fetchStations, updateStationPin } = useStations()
const router = useRouter()
const route = useRoute()

const { canManageEndpoints, canExecuteRemote } = useRbacPermission()
const { openContextMenu } = useGlobalContextMenu()

// View (`?view=`): table (default), cards, map.
type FleetView = 'table' | 'grid' | 'map'
const activeViewMode = computed<FleetView>({
  get() {
    const view = queryText(route.query.view)
    return view === 'grid' || view === 'map' ? view : 'table'
  },
  set(view) {
    const query = { ...route.query }
    if (view === 'table') delete query.view
    else query.view = view
    router.replace({ query })
  }
})
const stateFilter = ref<'all' | 'online' | 'offline'>('all')
const selectedController = ref<IndustrialController | null>(null)
const commandTargetController = ref<IndustrialController | null>(null)
const isCommandModalOpen = ref(false)
const quickViewTargetController = ref<IndustrialController | null>(null)
const isQuickViewModalOpen = ref(false)
const searchQuery = ref('')

const handleQuickView = (pc: IndustrialController) => {
  quickViewTargetController.value = pc
  isQuickViewModalOpen.value = true
}

// Plant CAD Floor Plans Catalog
const availableFloorPlans = AVAILABLE_FLOOR_PLANS
const currentPlanId = ref(DEFAULT_FLOOR_PLAN.id)
const currentPlan = computed<FloorPlanOption>(() => resolveFloorPlan(currentPlanId.value))

// Map Pinning & Linking State
const isPinningDialogOpen = ref(false)
const pinningHandle = ref('')
const pinningObjectName = ref('')
const pinningInitialId = ref('')
const pinningInitialType = ref<'client' | 'machine'>('client')
const pinningInitialAssociations = ref<string[]>([])
const activeMapPin = ref<string | null>(null)

const matchesState = (c: IndustrialController) =>
  stateFilter.value === 'all' || controllerOnline(c.lastOnline) === (stateFilter.value === 'online')

const filteredControllers = computed(() => {
  const q = searchQuery.value.trim().toLowerCase()
  return controllers.value.filter(c => matchesState(c) && (!q ||
    c.hostname.toLowerCase().includes(q) ||
    c.macAddress.toLowerCase().includes(q) ||
    (c.ipAddress && c.ipAddress.toLowerCase().includes(q)) ||
    (c.pinnedObjectHandle && c.pinnedObjectHandle.toLowerCase().includes(q)) ||
    (c.controlledMachines || []).some(m => (m.name || '').toLowerCase().includes(q) || (m.customIdentifier || '').toLowerCase().includes(q))
  ))
})

const stateOptions = computed(() => {
  const online = controllers.value.filter(c => controllerOnline(c.lastOnline)).length
  return [
    { value: 'all', label: t('clients.page.all'), count: controllers.value.length },
    { value: 'online', label: t('clients.page.online'), count: online },
    { value: 'offline', label: t('clients.page.offline'), count: controllers.value.length - online }
  ]
})

const handleRowContextMenu = (pc: IndustrialController, e: MouseEvent) => {
  openContextMenu(e, {
    entityType: 'controller',
    entityId: pc.id,
    entityName: pc.hostname || pc.name,
    handle: pc.pinnedObjectHandle || undefined,
    controllerId: pc.id,
    controllerHostname: pc.hostname,
    machineId: pc.controlledMachines?.[0]?.id,
    machineName: pc.controlledMachines?.[0]?.name,
    ownerTeam: pc.responsibleTeams?.[0] ? { name: pc.responsibleTeams[0].name } : undefined
  })
}

const searchedHandles = computed(() => {
  const list: string[] = []
  if (searchQuery.value) {
    const q = searchQuery.value.toLowerCase()
    controllers.value.forEach((c) => {
      if (
        c.hostname.toLowerCase().includes(q) ||
        c.macAddress.toLowerCase().includes(q) ||
        (c.pinnedObjectHandle && c.pinnedObjectHandle.toLowerCase().includes(q))
      ) {
        if (c.pinnedObjectHandle) list.push(c.pinnedObjectHandle)
        list.push(c.hostname)
      }
    })
  }
  if (activeMapPin.value && !list.includes(activeMapPin.value)) {
    list.push(activeMapPin.value)
  }
  if (selectedController.value?.pinnedObjectHandle && !list.includes(selectedController.value.pinnedObjectHandle)) {
    list.push(selectedController.value.pinnedObjectHandle)
  }
  return list
})

/** A controller opens on its own page. */
const handleSelectController = (pc: IndustrialController) => {
  router.push(controllerPath(pc.id))
}

/** Closes the map's peek at the selected pin. */
const handleCloseTelemetry = () => {
  selectedController.value = null
}

// Open Pinning Dialog directly for a Controller PC
const handleOpenPinDialogForPc = (pc: IndustrialController) => {
  pinningInitialType.value = 'client'
  pinningInitialId.value = pc.id
  pinningHandle.value = pc.pinnedObjectHandle || ''
  pinningObjectName.value = pc.hostname || pc.name
  pinningInitialAssociations.value = pc.controlledMachines ? pc.controlledMachines.map(m => m.id) : []
  isPinningDialogOpen.value = true
}

// Switch to Plant Map view and focus/highlight a specific DXF handle
const handleLocatePin = (handle: string) => {
  activeViewMode.value = 'map'
  activeMapPin.value = handle
  const match = controllers.value.find(c => c.pinnedObjectHandle === handle)
  if (match) selectedController.value = match
}

// Click on Map Entity
const handleMapObjectClick = (handle: string, _blockName: string) => {
  activeMapPin.value = handle
  const match = controllers.value.find(c => c.pinnedObjectHandle === handle || c.hostname === handle)
  if (match) {
    selectedController.value = match
  }
}

// Double-click on Map Entity -> Opens Spatial Pinning Dialog for that DXF Block
const handleMapObjectDblClick = (handle: string, blockName: string) => {
  activeMapPin.value = handle
  pinningHandle.value = handle
  pinningObjectName.value = blockName

  const matchedController = controllers.value.find(c => c.pinnedObjectHandle === handle)
  const matchedStation = stations.value.find(s => s.pinnedObjectHandle === handle)

  if (matchedController) {
    pinningInitialType.value = 'client'
    pinningInitialId.value = matchedController.id
    pinningInitialAssociations.value = matchedController.controlledMachines?.map(m => m.id) || []
  } else if (matchedStation) {
    pinningInitialType.value = 'machine'
    pinningInitialId.value = matchedStation.id
    pinningInitialAssociations.value = matchedStation.controllers?.map((c: any) => c.controllerId || c.id) || []
  } else {
    pinningInitialType.value = 'client'
    pinningInitialId.value = selectedController.value?.id || ''
    pinningInitialAssociations.value = []
  }

  isPinningDialogOpen.value = true
}

// Save spatial mapping from Pinning Dialog
const handlePinUpdate = async (type: 'machine' | 'client' | 'lateral', targetId: string, associatedIds: string[], customHandle?: string) => {
  const handleToUse = customHandle || pinningHandle.value
  if (!handleToUse && type !== 'lateral') return

  try {
    if (type === 'client') {
      await updateControllerPin(targetId, handleToUse, associatedIds)
    } else if (type === 'machine') {
      await updateStationPin(targetId, handleToUse, associatedIds)
    }
    await Promise.all([fetchControllers(true), fetchStations()])
    activeMapPin.value = handleToUse
  } catch (e) {
    // The server's reason: a shared station or client PC is read-only for organisation users (403).
    toast.error(fetchErrorMessage(e, t('clients.page.pinSaveFailed')))
  }
}

// Unpin DXF handle from controller
const handleUnpinPc = async (controller: IndustrialController) => {
  try {
    await updateControllerPin(controller.id, '')
    await fetchControllers(true)
  } catch (e) {
    toast.error(fetchErrorMessage(e, t('clients.page.unpinFailed')))
  }
}

const handleUnpinFromDialog = async (type: 'machine' | 'client', targetId: string) => {
  try {
    if (type === 'client') {
      await updateControllerPin(targetId, '')
    } else {
      await updateStationPin(targetId, '')
    }
    await Promise.all([fetchControllers(true), fetchStations()])
  } catch (e) {
    toast.error(fetchErrorMessage(e, t('clients.page.pinRemoveFailed')))
  }
}

const viewOptions = computed(() => [
  { value: 'table', label: t('clients.page.viewTable'), icon: Rows3, testId: 'clients-view-table' },
  { value: 'grid', label: t('clients.page.viewCards'), icon: Grid, testId: 'clients-view-grid' },
  { value: 'map', label: t('clients.page.viewMap'), icon: MapIcon, testId: 'clients-view-map' }
])

const handleQueueCommand = (pc: IndustrialController) => {
  commandTargetController.value = pc
  isCommandModalOpen.value = true
}

const handleManualSync = async () => {
  await Promise.all([fetchControllers(false), fetchStations()])
}

/**
 * Old deep links (`?selected=<id>&hostname=<h>`: bookmarks, notifications) go to the controller's own
 * page; a hostname fragment that names no controller stays what it was, a filter of the list.
 */
const applyControllerDeepLink = (loaded: boolean) => {
  const target = clientsRedirect(route.query, loaded ? controllers.value : undefined)
  if (target.path) {
    router.replace(target.path)
    return
  }
  if (target.pending || !target.filterText) return
  searchQuery.value = target.filterText
  const query = { ...route.query }
  delete query.selected
  delete query.hostname
  router.replace({ query })
}

const fleetLoaded = ref(false)
applyControllerDeepLink(false)

onMounted(async () => {
  await trackInitialLoad(Promise.all([fetchControllers(false), fetchStations()]))
  fleetLoaded.value = true
  applyControllerDeepLink(true)
})

// The map's peek follows the live record of the selected controller.
watch(() => controllers.value, (list) => {
  if (!selectedController.value) return
  const updated = list.find(c => c.id === selectedController.value?.id)
  if (updated) selectedController.value = updated
})

// Deep links that arrive while this page is already open.
watch(() => [queryText(route.query.selected), queryText(route.query.hostname)].join('\n'), () => applyControllerDeepLink(fleetLoaded.value))
</script>

<template>
  <div class="space-y-6 pb-12">
    <PageHeader :title="t('clients.page.title')" :subtitle="t('clients.page.subtitle')" :icon="Monitor">
      <template #actions>
        <Button
          variant="outline"
          size="sm"
          @click="handleManualSync"
          :disabled="isLoading"
          class="h-8 text-xs gap-1.5 cursor-pointer"
        >
          <RefreshCw :class="{ 'animate-spin': isLoading }" class="w-3.5 h-3.5" />
          <span>{{ t('clients.page.refresh') }}</span>
        </Button>
      </template>
    </PageHeader>

    <!-- Toolbar: filter, state chips, view switch (the global launcher, Ctrl/Cmd+K, searches everything) -->
    <div class="flex flex-col gap-3 lg:flex-row lg:items-center lg:justify-between">
      <div class="flex flex-wrap items-center gap-3 min-w-0">
        <div class="relative w-full sm:w-80">
          <Icon name="i-lucide-filter" class="absolute left-3 top-1/2 -translate-y-1/2 size-3.5 text-muted-foreground pointer-events-none" aria-hidden="true" />
          <input
            v-model="searchQuery"
            type="search"
            :aria-label="t('clients.page.filterLabel')"
            :placeholder="t('clients.page.filterPlaceholder')"
            class="w-full h-9 rounded-md border border-border bg-background pl-9 pr-3 text-sm outline-none focus:ring-2 focus:ring-ring/40"
            data-testid="controllers-filter"
          />
        </div>
        <ChipGroup v-model="stateFilter" :options="stateOptions" size="sm" :aria-label="t('clients.page.connectionState')" />
      </div>
      <div class="flex items-center gap-3">
        <span class="text-xs text-muted-foreground tabular-nums">{{ t('clients.page.shownOf', { shown: filteredControllers.length, total: controllers.length }) }}</span>
        <SegmentedControl
          v-model="activeViewMode"
          :aria-label="t('clients.page.view')"
          :options="viewOptions"
        />
      </div>
    </div>

    <!-- Main view: table (default) -->
    <template v-if="activeViewMode === 'table'">
      <SkeletonTable v-if="(isLoading || showSkeleton) && controllers.length === 0" />
      <ControllerTable
        v-else
        :controllers="filteredControllers"
        :can-manage-endpoints="canManageEndpoints"
        :can-execute-remote="canExecuteRemote"
        @quick-view="handleQuickView"
        @queue-command="handleQueueCommand"
        @context-menu="handleRowContextMenu"
      />
    </template>

    <!-- Cards -->
    <template v-else-if="activeViewMode === 'grid'">
      <ControllerGrid
        :controllers="filteredControllers"
        :loading="isLoading || showSkeleton"
        @select="handleSelectController"
        @queue-command="handleQueueCommand"
        @link-dxf="handleOpenPinDialogForPc"
        @locate-dxf="handleLocatePin"
        @quick-view="handleQuickView"
      />
    </template>

    <!-- Map: pins of the fleet; a selected pin shows a peek that links to the controller's page -->
    <template v-else>
      <div class="space-y-4">
        <div v-if="selectedController" class="space-y-2" data-testid="controller-peek">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <NuxtLink :to="controllerPath(selectedController.id)" class="inline-flex items-center gap-1.5 text-sm font-medium text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground" data-testid="controller-peek-open">
              {{ t('clients.page.openPage', { hostname: selectedController.hostname }) }}
            </NuxtLink>
            <button type="button" class="inline-flex items-center gap-1 text-xs text-muted-foreground hover:text-foreground cursor-pointer" @click="handleCloseTelemetry">
              <X class="w-3.5 h-3.5" /><span>{{ t('clients.page.close') }}</span>
            </button>
          </div>
          <ControllerTelemetryCard
            :controller="selectedController"
            @link-dxf="handleOpenPinDialogForPc"
            @locate-map="handleLocatePin"
            @unpin-dxf="handleUnpinPc"
            @quick-view="handleQuickView"
            @queue-command="handleQueueCommand"
          />
        </div>

        <!-- Floor Plan CAD Switcher Toolbar -->
        <div class="p-3.5 bg-card border border-border rounded-lg flex flex-col sm:flex-row sm:items-center justify-between gap-3">
          <div class="flex items-center gap-3">
            <Layers class="size-4 shrink-0 text-muted-foreground" />
            <div>
              <span class="text-xs text-muted-foreground block">{{ t('clients.page.activeLayout') }}</span>
              <h4 class="text-sm font-semibold text-foreground">{{ currentPlan.name }}</h4>
            </div>
          </div>

          <div class="flex items-center gap-2">
            <!-- Floor Plan Switcher Popover -->
            <Popover>
              <PopoverTrigger as-child>
                <Button variant="outline" size="sm" class="bg-card border-border text-foreground rounded-lg h-8 px-3 text-xs font-medium flex items-center gap-2 hover:bg-accent cursor-pointer">
                  <Layers class="w-3.5 h-3.5 text-primary" />
                  <span>{{ currentPlan.name }}</span>
                  <ChevronDown class="w-3 h-3 text-muted-foreground ml-1" />
                </Button>
              </PopoverTrigger>
              <PopoverContent align="end" class="w-80 p-2 bg-popover border-border shadow-xl text-foreground max-h-96 overflow-y-auto custom-scrollbar">
                <div class="px-3 py-1.5 text-xs font-semibold text-muted-foreground border-b border-border mb-1">
                  {{ t('clients.page.selectDrawing') }}
                </div>
                <div
                  v-for="plan in availableFloorPlans"
                  :key="plan.id"
                  @click="currentPlanId = plan.id"
                  class="p-2 rounded-lg cursor-pointer transition-colors flex items-center justify-between group"
                  :class="currentPlanId === plan.id ? 'bg-primary/10 text-primary border border-primary/30' : 'hover:bg-muted/60 text-muted-foreground'"
                >
                  <div class="flex flex-col">
                    <span class="text-xs font-medium group-hover:text-foreground" :class="{ 'text-foreground font-semibold': currentPlanId === plan.id }">{{ plan.name }}</span>
                    <span class="text-2xs text-muted-foreground font-mono">{{ plan.badge }}</span>
                  </div>
                  <CheckCircle2 v-if="currentPlanId === plan.id" class="w-3.5 h-3.5 text-primary" />
                </div>
              </PopoverContent>
            </Popover>

            <!-- Manual Pin Button -->
            <Button
              size="sm"
              @click="handleMapObjectDblClick('', t('clients.page.customCoordinate'))"
              class="bg-primary hover:bg-primary/90 text-primary-foreground rounded-lg h-8 px-3 text-xs font-medium flex items-center gap-1.5 cursor-pointer"
            >
              <MapPin class="size-3.5" />
              <span>{{ t('clients.page.pinController') }}</span>
            </Button>
          </div>
        </div>

        <!-- Interactive Map Canvas Container -->
        <div class="h-[620px] rounded-lg overflow-hidden border border-border relative bg-card">
          <InteractiveMapCanvas
            :dxf-url="currentPlan.url"
            :highlighted-handles="searchedHandles"
            :active-pin="activeMapPin || selectedController?.pinnedObjectHandle"
            @object-clicked="handleMapObjectClick"
            @object-dblclicked="handleMapObjectDblClick"
          />

          <!-- Map Usage Helper Overlay Pill -->
          <div class="absolute bottom-4 left-4 pointer-events-none bg-card/90 border border-border px-3 py-1.5 rounded-lg flex items-center gap-2 text-xs text-foreground">
            <span>{{ t('clients.page.mapHint') }}</span>
          </div>
        </div>
      </div>
    </template>

    <!-- Signed Command Modal -->
    <ControllerCommandModal
      :controller="commandTargetController"
      :open="isCommandModalOpen"
      @update:open="isCommandModalOpen = $event"
      @submitted="fetchControllers(false)"
    />

    <!-- Remote Quick View Modal (VNC / DameWare MRC / RDP) -->
    <RemoteQuickViewModal
      :controller="quickViewTargetController"
      :open="isQuickViewModalOpen"
      @update:open="isQuickViewModalOpen = $event"
    />

    <!-- Spatial DXF Coordinate Mapping & Pinning Modal Dialog -->
    <MapPinningDialog
      :open="isPinningDialogOpen"
      :handle="pinningHandle"
      :object-name="pinningObjectName"
      :machines="stations"
      :clients="controllers"
      :initial-type="pinningInitialType"
      :initial-id="pinningInitialId"
      :initial-associations="pinningInitialAssociations"
      @update:open="isPinningDialogOpen = $event"
      @pin="handlePinUpdate"
      @unpin="handleUnpinFromDialog"
    />
  </div>
</template>

<style scoped>
.custom-scrollbar::-webkit-scrollbar {
  width: 5px;
}
.custom-scrollbar::-webkit-scrollbar-track {
  background: rgba(15, 23, 42, 0.4);
  border-radius: 9999px;
}
.custom-scrollbar::-webkit-scrollbar-thumb {
  background: rgba(130, 143, 159, 0.4);
  border-radius: 9999px;
}
</style>
