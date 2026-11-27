<script setup lang="ts">
import { ref, onMounted, computed, nextTick, watch } from 'vue'
import { AVAILABLE_FLOOR_PLANS, DEFAULT_FLOOR_PLAN, resolveFloorPlan, type FloorPlanOption } from '~/utils/floorPlans'
import { useRouter, useRoute } from 'vue-router'
import InteractiveMapCanvas from '~/components/map/InteractiveMapCanvas.vue'
import TelemetryBubblePresetPicker from '~/components/map/TelemetryBubblePresetPicker.vue'
import { BUILT_IN_BUBBLE_PRESETS, type BubbleFields } from '~/utils/telemetryBubblePresets'
import { Card, CardHeader, CardTitle, CardContent } from '@/components/ui/card'
import { Button } from '@/components/ui/button'
import { MonitorIcon, MapPinIcon, Cpu, Layers, ChevronDown, Map as MapIcon, Activity, AlertTriangle, Radio } from 'lucide-vue-next'
import { Popover, PopoverTrigger, PopoverContent } from '@/components/ui/popover'
import { useStations } from '~/composables/useStations'
import { useControllers } from '~/composables/useControllers'
import { useGlobalContextMenu } from '~/composables/useGlobalContextMenu'
import type { ContextMenuContextData } from '~/types/contextMenu'
import { useMaintenance } from '~/composables/useMaintenance'
import { useStationTelemetry, type StationTelemetryKpi } from '~/composables/useStationTelemetry'
import { resolvePreferredTechnician } from '~/utils/technicianInheritance'
import { queryText, resolveMapFocus } from '~/utils/deepLinkQueries'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { Skeleton } from '~/components/ui/skeleton'
import { skeletonWidth } from '~/utils/pageSkeleton'
import { pinStationsByHandle } from '~/utils/mapPinStations'
import { machinePath } from '~/utils/entityLinks'
import { STATION_PIN_TONES, STATION_PIN_TONE_ORDER, PIN_LOW_OEE_PERCENT } from '~/utils/stationPinState'
import { useAppI18n } from '~/composables/useAppI18n'
import { ticketTitleText } from '~/utils/ticketGeneratedText'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// i18n: every user-visible text goes through t()
// i18n-allow: OEE, RPM, mm, DXF
const { t, tEnum } = useAppI18n()

const router = useRouter()
const route = useRoute()
const { stations, fetchStations, updateStationPin } = useStations()
const { controllers, fetchControllers, updateControllerPin } = useControllers()
const { openContextMenu } = useGlobalContextMenu()
const { tickets, fetchTickets } = useMaintenance()
const { stationKpis, stationKpiList, stationKpisError, fetchStationKpis, getStationKpi, getStationSla, getStationOscillation } = useStationTelemetry()

// Overlay Controls
const showTelemetryOverlays = ref(true)
const overlayFilterMode = ref<'all' | 'alerts_only' | 'hover_only'>('alerts_only')
// Which readings the bubbles show: a built-in or the user's own saved preset (TelemetryBubblePresetPicker).
const bubbleFields = ref<BubbleFields>({ ...BUILT_IN_BUBBLE_PRESETS[0]!.fields })
const showOeeBadge = computed(() => bubbleFields.value.oee)
const showYieldBadge = computed(() => bubbleFields.value.yield)
const showPartsHourBadge = computed(() => bubbleFields.value.partsHour)
const showSlaBadge = computed(() => bubbleFields.value.sla)
const showOscillationBadge = computed(() => bubbleFields.value.oscillation)
const expandedHandles = ref<string[]>([])

const handleCreateTicket = (handle: string) => {
  router.push({
    path: '/dashboard/tickets/new',
    query: { stationId: handle }
  })
}

const handleViewTicket = (ticketId: string) => {
  router.push(`/dashboard/tickets/${ticketId}`)
}

const activeStationKpi = computed(() => {
  if (!activePin.value) return null
  return getStationKpi(activePin.value)
})

// Pin handle → the machine it stands for: tickets name the machine id, pins only know the DXF handle.
const pinStations = computed(() => pinStationsByHandle(stations.value as any[], controllers.value as any[]))
const activePinStation = computed(() => (activePin.value ? pinStations.value[activePin.value.toUpperCase()] ?? null : null))
const activeStationPath = computed(() => (activePinStation.value?.machineId ? machinePath(activePinStation.value.machineId) : null))

const activeStationSla = computed(() => {
  if (!activePin.value) return null
  return getStationSla(activePin.value, tickets.value, activePinStation.value?.keys ?? [])
})

const activeStationOscillation = computed(() => {
  if (!activePin.value) return null
  return getStationOscillation(activePin.value)
})

const fleetKpiSummary = computed(() => {
  // stationKpis is indexed by handle *and* stationId; use the de-duplicated list for aggregates.
  const kpis = stationKpiList.value
  const allTickets = tickets.value || []
  const openTkts = allTickets.filter(t => t.status !== 'Resolved' && t.status !== 'Closed')
  const breachedCount = openTkts.filter(t => t.slaDueAt && new Date(t.slaDueAt).getTime() < Date.now()).length

  if (kpis.length === 0) {
    // No reported telemetry: show an explicit empty state rather than placeholder numbers.
    return { hasData: false, avgOee: null, avgYield: null, totalThroughput: null, totalSlaTickets: openTkts.length, breachedCount }
  }

  // Aggregate only over stations that actually reported each value.
  const reported = (pick: (k: StationTelemetryKpi) => number | null) =>
    kpis.map(pick).filter((v): v is number => v !== null)
  const mean = (vals: number[]) => (vals.length ? Number((vals.reduce((a, b) => a + b, 0) / vals.length).toFixed(1)) : null)
  const avgOee = mean(reported(k => k.oee))
  const avgYield = mean(reported(k => k.yield))
  const rates = reported(k => k.partsPerHour)
  const totalThroughput = rates.length ? Math.round(rates.reduce((a, b) => a + b, 0)) : null

  const hasData = avgOee !== null || avgYield !== null || totalThroughput !== null
  return { hasData, avgOee, avgYield, totalThroughput, totalSlaTickets: openTkts.length, breachedCount }
})

const resetMapView = () => {
  activePin.value = null
  activeBlockName.value = null
  selectedAssetId.value = null
  currentPlanId.value = DEFAULT_FLOOR_PLAN.id
  router.push('/dashboard/map')
  fetchStations()
  fetchControllers()
  fetchTickets()
  fetchStationKpis()
}

const availableFloorPlans = AVAILABLE_FLOOR_PLANS
const currentPlanId = ref(DEFAULT_FLOOR_PLAN.id)
const currentPlan = computed<FloorPlanOption>(() => resolveFloorPlan(currentPlanId.value))

const activePin = ref<string | null>(null)
const activeBlockName = ref<string | null>(null)
const isPinningDialogOpen = ref(false)
const selectedAssetId = ref<string | null>(null)
const sidebarScrollContainer = ref<any>(null)
const assetItemRefs = new Map<string, HTMLElement>()

const setAssetItemRef = (id: string, el: any) => {
  if (el) {
    assetItemRefs.set(id, el.$el || el)
  } else {
    assetItemRefs.delete(id)
  }
}

const scrollToAsset = async (handle: string) => {
  if (!handle) return

  // 1. Direct match with Client PC
  let targetAsset = pinnedAssets.value.find(a => a.handle === handle && a.type === 'Client PC')

  // 2. Machine match whose associated controller PC is in pinnedAssets
  if (!targetAsset) {
    const station = stations.value.find(s => s.pinnedObjectHandle === handle)
    if (station && station.controllers && station.controllers.length > 0) {
      const controllerIds = station.controllers.map((c: any) => c.controllerId || c.id)
      targetAsset = pinnedAssets.value.find(a => a.type === 'Client PC' && controllerIds.includes(a.id))
    }
  }

  // 3. Fallback to any pinned asset with this handle (e.g. Machine)
  if (!targetAsset) {
    targetAsset = pinnedAssets.value.find(a => a.handle === handle)
  }

  if (targetAsset) {
    selectedAssetId.value = targetAsset.id
    await nextTick()
    const container = sidebarScrollContainer.value?.$el || sidebarScrollContainer.value
    const el = assetItemRefs.get(targetAsset.id) ||
      container?.querySelector?.(`[data-asset-id="${targetAsset.id}"]`) ||
      (typeof document !== 'undefined' ? document.getElementById(`pinned-asset-${targetAsset.id}`) : null)

    if (el && typeof (el as HTMLElement).scrollIntoView === 'function') {
      (el as HTMLElement).scrollIntoView({ behavior: 'smooth', block: 'nearest' })
    }
  } else {
    selectedAssetId.value = null
  }
}

const handleObjectClick = (handle: string, blockName: string) => {
  activePin.value = handle
  activeBlockName.value = blockName
  scrollToAsset(handle)
}

const handleObjectDblClick = (handle: string, blockName: string) => {
  activePin.value = handle
  activeBlockName.value = blockName
  isPinningDialogOpen.value = true
  scrollToAsset(handle)
}

const handleMapClick = () => {
  activePin.value = null
  activeBlockName.value = null
  selectedAssetId.value = null
  expandedHandles.value = []
}

const selectAsset = (asset: any) => {
  activePin.value = asset.handle
  selectedAssetId.value = asset.id
}

const handlePinUpdate = async (type: 'machine' | 'client' | 'lateral', targetId: string, associatedIds: string[]) => {
  if (!activePin.value) return

  try {
    if (type === 'machine') {
      await updateStationPin(targetId, activePin.value, associatedIds)
    } else if (type === 'client') {
      await updateControllerPin(targetId, activePin.value, associatedIds)
    }
    await Promise.all([fetchStations(), fetchControllers()])
  } catch (e) {
    console.error('Failed to update spatial mapping:', e)
  }
}

const handleObjectContextMenu = (handle: string, blockName: string, e: MouseEvent, scrollSidebar = true) => {
  activePin.value = handle
  activeBlockName.value = blockName
  if (scrollSidebar) scrollToAsset(handle)

  const station = stations.value.find(s => s.pinnedObjectHandle === handle || s.name === handle || s.customIdentifier === handle)
  const controller = controllers.value.find(c => c.pinnedObjectHandle === handle || c.hostname === handle || c.name === handle)

  let resolvedController = controller
  const firstControllerLink = station?.controllers?.[0]
  if (!resolvedController && firstControllerLink) {
    const cid = firstControllerLink.controllerId || firstControllerLink.id
    resolvedController = controllers.value.find(c => c.id === cid)
  }

  let resolvedStation = station
  const firstControlledMachine = controller?.controlledMachines?.[0]
  if (!resolvedStation && firstControlledMachine) {
    const mid = firstControlledMachine.id
    resolvedStation = stations.value.find(s => s.id === mid)
  }

  let ownerTeam: { id?: string; name: string } | undefined
  const firstOwningTeam = resolvedStation?.responsibleTeams?.[0] ?? resolvedController?.responsibleTeams?.[0]
  if (firstOwningTeam) {
    ownerTeam = { name: firstOwningTeam.name }
  }

  let ownerPerson: { id?: string; name: string } | undefined
  if ((resolvedStation as any)?.preferredTechnicianName) {
    ownerPerson = { name: (resolvedStation as any).preferredTechnicianName }
  } else if ((resolvedController as any)?.preferredTechnicianName) {
    ownerPerson = { name: (resolvedController as any).preferredTechnicianName }
  } else {
    const pref = resolvePreferredTechnician(resolvedStation?.id, (resolvedStation as any)?.machineType, undefined, [], [])
    if (pref?.technicianName) {
      ownerPerson = { name: pref.technicianName }
    }
  }

  const relevantTickets = tickets.value.filter(t =>
    (resolvedStation && (t.stationId === resolvedStation.id || t.stationId === resolvedStation.customIdentifier)) ||
    (t.tags && t.tags.includes(handle))
  )

  const contextData: ContextMenuContextData = {
    entityType: resolvedStation ? 'machine' : resolvedController ? 'controller' : 'map-node',
    entityId: resolvedStation?.id || resolvedController?.id || handle,
    entityName: resolvedStation?.name || resolvedController?.hostname || blockName || handle,
    handle,
    machineId: resolvedStation?.id,
    machineName: resolvedStation?.name || resolvedStation?.customIdentifier,
    controllerId: resolvedController?.id,
    controllerHostname: resolvedController?.hostname,
    ownerTeam,
    ownerPerson,
    tickets: relevantTickets.map(t => ({ id: t.id, title: ticketTitleText(t), status: t.status }))
  }

  openContextMenu(e, contextData)
}

const handleMapContextMenu = (e: MouseEvent) => {
  openContextMenu(e, {
    entityType: 'general',
    entityName: currentPlan.value.name,
    handle: currentPlan.value.id
  })
}

const handlePinnedAssetContextMenu = (asset: any, e: MouseEvent) => {
  // The right-clicked row is on screen already; scrolling the list would move it from under the menu.
  selectedAssetId.value = asset.id
  handleObjectContextMenu(asset.handle, asset.name, e, false)
}

const pinnedAssets = computed(() => {
  const list: any[] = []
  controllers.value.forEach((c) => {
    if (c.pinnedObjectHandle) {
      list.push({ id: c.id, name: c.hostname || c.name, handle: c.pinnedObjectHandle, type: 'Client PC' })
    }
  })
  stations.value.forEach((m) => {
    if (m.pinnedObjectHandle) {
      list.push({ id: m.id, name: m.customIdentifier || m.name, handle: m.pinnedObjectHandle, type: 'Machine' })
    }
  })
  return list
})

const activePinAssociations = computed(() => {
  if (!activePin.value) return []
  const asset = pinnedAssets.value.find(a => a.handle === activePin.value)
  if (!asset) return []

  if (asset.type === 'Machine') {
    const station = stations.value.find(s => s.id === asset.id)
    return station?.controllers?.map((c: any) => c.controllerId || c.id) || []
  } else {
    const pc = controllers.value.find(c => c.id === asset.id)
    return pc?.controlledMachines?.map((m: any) => m.id) || []
  }
})

const activePinEntityId = computed(() => {
  return pinnedAssets.value.find(a => a.handle === activePin.value)?.id || ''
})

const activePinType = computed(() => {
  const type = pinnedAssets.value.find(a => a.handle === activePin.value)?.type
  return type === 'Client PC' ? 'client' : 'machine'
})

// ── Deep link: ?stationId=<handle> (telemetry hub, context menu) ──────────────
// Selects the station on the plan and in the anchor list. The value is put on the map once per
// request; when the directories arrive later it is upgraded to the pinned asset, unless the user
// has selected something else in the meantime.
const focusRequest = computed(() => queryText(route?.query?.stationId))
let focusShown = ''
let focusResolved = ''

const applyFocusRequest = () => {
  const wanted = focusRequest.value
  if (!wanted) {
    focusShown = ''
    focusResolved = ''
    return
  }
  if (focusResolved === wanted) return
  const target = resolveMapFocus(wanted, stations.value, controllers.value)
  if (!target) return
  const isFirst = focusShown !== wanted
  const untouched = activePin.value === wanted || activePin.value === target.handle
  if (isFirst || (target.resolved && untouched)) {
    focusShown = wanted
    activePin.value = target.handle
    activeBlockName.value = target.name || null
  }
  if (target.resolved) {
    focusResolved = wanted
    if (isFirst || untouched) scrollToAsset(target.handle)
  }
}

watch([focusRequest, stations, controllers], applyFocusRequest, { immediate: true })

// Pinned-anchor list and fleet KPI ticker show skeletons in the server render and until their first
// load settles (none when the fleet is already cached); the floor plan has its own canvas skeleton.
const { showSkeleton: anchorsFirstLoad, track: trackAnchorsLoad } = useInitialLoad(() => stations.value.length > 0 || controllers.value.length > 0)
const { showSkeleton: kpisFirstLoad, track: trackKpisLoad } = useInitialLoad(() => stationKpiList.value.length > 0)

onMounted(() => {
  trackAnchorsLoad(Promise.all([
    stations.value.length === 0 ? fetchStations() : undefined,
    controllers.value.length === 0 ? fetchControllers() : undefined
  ]))
  fetchTickets()
  trackKpisLoad(fetchStationKpis())
})
</script>

<template>
  <div class="space-y-6 h-full text-foreground pb-12">
    <!-- Header with Floor Plan Dropdown Selector -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-2 border-b border-border">
      <div
        role="button"
        tabindex="0"
        @click="resetMapView"
        @keydown.enter="resetMapView"
        class="flex items-center gap-3 cursor-pointer select-none group p-1 -m-1 rounded-lg transition-colors hover:bg-muted/60"
        :title="t('map.page.resetHint')"
      >
        <MapIcon class="size-6 shrink-0 text-muted-foreground" />
        <div>
          <h1 class="text-2xl font-bold tracking-tight text-foreground transition-colors">
            {{ t('map.page.title') }}
          </h1>
          <p class="text-sm text-muted-foreground mt-0.5 transition-colors">
            {{ t('map.page.subtitle') }}
          </p>
        </div>
      </div>

      <div class="flex items-center gap-3">
        <!-- Floor Plan Switcher -->
        <Popover>
          <PopoverTrigger as-child>
            <Button variant="outline" size="sm" class="bg-card border-border text-foreground rounded-lg h-8 px-3 text-xs font-medium flex items-center gap-2 hover:bg-muted transition-colors">
              <Layers class="size-3.5 text-indigo-600 dark:text-indigo-400" />
              <span>{{ currentPlan.name }}</span>
              <ChevronDown class="size-3 text-muted-foreground ml-1" />
            </Button>
          </PopoverTrigger>
          <PopoverContent align="end" class="w-80 p-1.5 bg-card border-border shadow-2xl text-foreground max-h-96 overflow-y-auto rounded-lg">
            <div class="px-3 py-1.5 text-xs font-medium text-muted-foreground border-b border-border mb-1">
              {{ t('map.page.selectDrawing') }}
            </div>
            <div
              v-for="plan in availableFloorPlans"
              :key="plan.id"
              @click="currentPlanId = plan.id"
              class="p-2 rounded-lg cursor-pointer transition-colors flex items-center justify-between group"
              :class="currentPlanId === plan.id ? 'bg-indigo-500/10 text-indigo-600 dark:text-indigo-300 border border-indigo-500/30' : 'hover:bg-muted text-muted-foreground hover:text-foreground'"
            >
              <div class="flex flex-col">
                <span class="text-xs font-medium text-foreground">{{ plan.name }}</span>
                <span class="text-2xs text-muted-foreground font-mono">{{ plan.url }}</span>
              </div>
              <span class="text-2xs font-medium px-1.5 py-0.5 rounded bg-muted border border-border text-muted-foreground group-hover:text-foreground">
                {{ plan.badge }}
              </span>
            </div>
          </PopoverContent>
        </Popover>

        <div class="flex items-center gap-2 px-3 py-1 bg-emerald-500/10 border border-emerald-500/20 rounded-lg h-8">
          <span class="size-2 rounded-full bg-emerald-600 dark:bg-emerald-400"></span>
          <span class="text-xs font-medium text-emerald-600 dark:text-emerald-400">{{ t('map.page.liveSync') }}</span>
        </div>
      </div>
    </div>

    <div class="grid grid-cols-1 lg:grid-cols-4 gap-6 h-[calc(100vh-220px)]">
      <!-- Map Canvas Area -->
      <div class="lg:col-span-3 h-full rounded-lg overflow-hidden border border-border relative bg-card">
        <!-- Floating Telemetry HUD Toolbar -->
        <div class="absolute top-3 left-3 right-3 flex flex-wrap items-center justify-between gap-2 z-20 pointer-events-auto">
          <!-- Left: Overlay Mode Controls -->
          <div class="flex items-center gap-1.5 p-1 bg-slate-950/90 rounded-lg border border-slate-800">
            <!-- Master Toggle Button -->
            <button
              type="button"
              @click="showTelemetryOverlays = !showTelemetryOverlays"
              class="flex items-center gap-1.5 px-2.5 py-1 rounded-lg text-xs font-semibold transition-colors"
              :class="showTelemetryOverlays ? 'bg-indigo-600 text-white' : 'text-slate-400 hover:text-slate-200 hover:bg-slate-800/60'"
            >
              <Activity class="size-3.5" :class="showTelemetryOverlays ? 'text-emerald-300' : ''" />
              <span>{{ t('map.hud.telemetry') }}</span>
              <span
                class="size-1.5 rounded-full"
                :class="showTelemetryOverlays ? 'bg-emerald-400' : 'bg-slate-500'"
              ></span>
            </button>

            <!-- Mode Filter Pills -->
            <template v-if="showTelemetryOverlays">
              <div class="h-4 w-px bg-slate-800 mx-0.5"></div>

              <button
                type="button"
                @click="overlayFilterMode = 'alerts_only'"
                class="px-2 py-1 rounded-lg text-2xs font-medium transition-colors"
                :class="overlayFilterMode === 'alerts_only' ? 'bg-amber-500/20 text-amber-300 border border-amber-500/40 font-semibold' : 'text-slate-400 hover:text-slate-200'"
                :title="t('map.hud.alertsTitle', { percent: PIN_LOW_OEE_PERCENT })"
              >
                {{ t('map.hud.alerts') }}
              </button>

              <button
                type="button"
                @click="overlayFilterMode = 'all'"
                class="px-2 py-1 rounded-lg text-2xs font-medium transition-colors"
                :class="overlayFilterMode === 'all' ? 'bg-indigo-500/20 text-indigo-300 border border-indigo-500/40 font-semibold' : 'text-slate-400 hover:text-slate-200'"
                :title="t('map.hud.allTitle')"
              >
                {{ t('map.hud.all') }}
              </button>

              <button
                type="button"
                @click="overlayFilterMode = 'hover_only'"
                class="px-2 py-1 rounded-lg text-2xs font-medium transition-colors"
                :class="overlayFilterMode === 'hover_only' ? 'bg-slate-800 text-slate-200 font-semibold' : 'text-slate-400 hover:text-slate-200'"
                :title="t('map.hud.hoverTitle')"
              >
                {{ t('map.hud.hover') }}
              </button>

              <button
                type="button"
                @click="bubbleFields = { ...bubbleFields, oscillation: !bubbleFields.oscillation }"
                class="px-2 py-1 rounded-lg text-2xs font-medium transition-colors flex items-center gap-1"
                :class="showOscillationBadge ? 'bg-cyan-500/20 text-cyan-300 border border-cyan-500/40 font-semibold' : 'text-slate-400 hover:text-slate-200'"
                :title="t('map.hud.dynamicsTitle')"
              >
                <Radio class="size-3" :class="showOscillationBadge ? 'text-cyan-400' : ''" />
                <span>{{ t('map.hud.dynamics') }}</span>
              </button>

              <TelemetryBubblePresetPicker v-model:fields="bubbleFields" />
            </template>
          </div>

          <!-- Right: Fleet Stats Ticker -->
          <div class="hidden md:flex items-center gap-3 px-3 py-1 bg-slate-950/90 rounded-lg border border-slate-800 text-xs font-mono">
            <div v-if="kpisFirstLoad" class="flex items-center gap-3" role="status" aria-busy="true">
              <span class="sr-only">{{ t('map.hud.loadingFleet') }}</span>
              <Skeleton class="h-3 w-20 bg-slate-800" />
              <Skeleton class="h-3 w-20 bg-slate-800" />
              <Skeleton class="h-3 w-24 bg-slate-800" />
            </div>
            <template v-else-if="fleetKpiSummary.hasData">
              <div class="flex items-center gap-1.5 text-slate-300">
                <span class="text-slate-500">OEE:</span>
                <span class="font-bold text-emerald-400">{{ fleetKpiSummary.avgOee ?? '—' }}%</span>
              </div>
              <span class="text-slate-700">•</span>
              <div class="flex items-center gap-1.5 text-slate-300">
                <span class="text-slate-500">{{ t('map.hud.yield') }}</span>
                <span class="font-bold text-cyan-400">{{ fleetKpiSummary.avgYield ?? '—' }}%</span>
              </div>
              <span class="text-slate-700">•</span>
              <div class="flex items-center gap-1.5 text-slate-300">
                <span class="text-slate-500">{{ t('map.hud.rate') }}</span>
                <span class="font-bold text-indigo-400">{{ t('map.hud.piecesPerHour', { count: fleetKpiSummary.totalThroughput ?? '—' }) }}</span>
              </div>
            </template>
            <div
              v-else
              class="flex items-center gap-1.5 text-slate-400"
              :title="stationKpisError || t('map.hud.noKpisYet')"
            >
              <span>{{ stationKpisError ? t('map.hud.telemetryUnavailable') : t('map.hud.noStationTelemetry') }}</span>
            </div>
            <span class="text-slate-700">•</span>
            <div class="flex items-center gap-1.5">
              <span class="text-slate-500">SLA:</span>
              <span
                class="font-bold px-1.5 py-0.2 rounded text-2xs"
                :class="fleetKpiSummary.breachedCount > 0 ? 'bg-rose-500/20 text-rose-400 border border-rose-500/40' : 'bg-amber-500/20 text-amber-400 border border-amber-500/40'"
              >
                {{ t('map.hud.tickets', { count: fleetKpiSummary.totalSlaTickets }) }}
              </span>
            </div>
          </div>
        </div>

        <InteractiveMapCanvas
          :dxf-url="currentPlan.url"
          :active-pin="activePin"
          :show-telemetry-overlays="showTelemetryOverlays"
          :overlay-filter-mode="overlayFilterMode"
          :show-oee="showOeeBadge"
          :show-yield="showYieldBadge"
          :show-parts-hour="showPartsHourBadge"
          :show-sla="showSlaBadge"
          :show-oscillation="showOscillationBadge"
          :expanded-handles="expandedHandles"
          :station-kpis="stationKpis"
          :station-tickets="tickets"
          :pin-stations="pinStations"
          @object-clicked="handleObjectClick"
          @object-dblclicked="handleObjectDblClick"
          @object-contextmenu="handleObjectContextMenu"
          @map-clicked="handleMapClick"
          @map-contextmenu="handleMapContextMenu"
          @create-ticket="handleCreateTicket"
          @view-ticket="handleViewTicket"
        />

        <!-- Pin legend: colours are sampled every 500 ms (staggered) and on hub alerts / ticket changes -->
        <div class="absolute bottom-4 left-4 right-24 p-2.5 bg-card/90 backdrop-blur-md rounded-lg border border-border shadow-sm flex flex-wrap items-center gap-x-3 gap-y-1 z-10 pointer-events-none text-2xs" data-pin-legend>
          <div v-for="tone in STATION_PIN_TONE_ORDER" :key="tone" class="flex items-center gap-1.5">
            <span class="size-2.5 rounded-full shrink-0" :style="{ backgroundColor: STATION_PIN_TONES[tone].color }"></span>
            <span class="font-medium text-foreground">{{ t(`map.pinTone.${tone}`) }}</span>
          </div>
          <span class="text-muted-foreground sm:border-l sm:border-border sm:pl-3">{{ t('map.legend.hint') }}</span>
        </div>
      </div>

      <!-- Spatial Sidebar -->
      <div class="h-full flex flex-col overflow-hidden">
        <Card class="border border-border flex-1 flex flex-col bg-card rounded-lg overflow-hidden">
          <CardHeader class="p-4 border-b border-border bg-muted/40">
            <CardTitle class="text-xs font-semibold text-muted-foreground flex items-center gap-2">
              <MapPinIcon class="size-3.5 text-indigo-600 dark:text-indigo-400" />
              {{ t('map.anchors.title', { count: pinnedAssets.length }) }}
            </CardTitle>
          </CardHeader>

          <!-- Active Station Live Telemetry Inspection Card -->
          <div v-if="activePin && activeStationPath" class="px-3 pt-3 bg-muted/60 text-2xs">
            <NuxtLink :to="activeStationPath" class="font-semibold text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground" data-testid="map-open-station">
              {{ t('map.anchors.openStation', { station: activePin }) }}
            </NuxtLink>
          </div>
          <div v-if="activePin && !activeStationKpi" class="p-3 bg-muted/60 border-b border-border text-2xs text-muted-foreground">
            <span class="font-mono font-bold text-foreground">{{ activePin }}</span>
            {{ t('map.anchors.noTelemetry') }}
          </div>
          <div v-if="activeStationKpi" class="p-3 bg-muted/60 border-b border-border flex flex-col gap-2">
            <div class="flex items-center justify-between">
              <span class="text-xs font-bold text-foreground font-mono">{{ activePin }}</span>
              <span
                :class="{
                  'bg-emerald-500/15 text-emerald-600 dark:text-emerald-400 border-emerald-500/30': activeStationKpi.operationalStatus === 'RUNNING',
                  'bg-amber-500/15 text-amber-600 dark:text-amber-400 border-amber-500/30': activeStationKpi.operationalStatus === 'IDLE' || activeStationKpi.operationalStatus === 'WARNING',
                  'bg-rose-500/15 text-rose-600 dark:text-rose-400 border-rose-500/30': activeStationKpi.operationalStatus === 'FAULTED'
                }"
                class="text-2xs px-1.5 py-0.2 rounded font-semibold border"
              >
                {{ tEnum('kiosk.telemetry.state', activeStationKpi.operationalStatus) }}
              </span>
            </div>
            <p class="text-2xs text-muted-foreground truncate">{{ activeStationKpi.name }}</p>

            <!-- At-A-Glance Stats Grid -->
            <div class="grid grid-cols-3 gap-1.5 p-2 bg-card rounded-lg border border-border text-center">
              <div>
                <span class="text-xs text-muted-foreground font-medium">OEE</span>
                <p class="text-xs font-bold font-mono text-emerald-600 dark:text-emerald-400">{{ activeStationKpi.oee ?? '—' }}%</p>
              </div>
              <div class="border-l border-border">
                <span class="text-xs text-muted-foreground font-medium">{{ t('map.anchors.yield') }}</span>
                <p class="text-xs font-bold font-mono text-cyan-600 dark:text-cyan-400">{{ activeStationKpi.yield ?? '—' }}%</p>
              </div>
              <div class="border-l border-border">
                <span class="text-xs text-muted-foreground font-medium">{{ t('map.anchors.rate') }}</span>
                <p class="text-xs font-bold font-mono text-indigo-600 dark:text-indigo-400">{{ t('map.anchors.perHour', { count: activeStationKpi.partsPerHour ?? '—' }) }}</p>
              </div>
            </div>

            <!-- Active Machine Sub-Second Dynamics -->
            <div v-if="activeStationOscillation" class="flex items-center justify-between p-1.5 bg-cyan-500/10 border border-cyan-500/20 rounded-lg text-2xs font-mono">
              <div class="flex items-center gap-1.5 text-cyan-600 dark:text-cyan-300">
                <Radio class="size-3 text-cyan-500 shrink-0" />
                <span>{{ t('map.anchors.vibration') }} <strong>{{ activeStationOscillation.vibrationMmS !== null ? activeStationOscillation.vibrationMmS.toFixed(2) : '—' }}</strong> mm/s</span>
              </div>
              <span class="text-muted-foreground">{{ activeStationOscillation.spindleRpm !== null ? Math.round(activeStationOscillation.spindleRpm) : '—' }} RPM</span>
            </div>

            <!-- Active SLA Section -->
            <div v-if="activeStationSla && activeStationSla.openTickets > 0" class="flex items-center justify-between p-1.5 bg-amber-500/10 border border-amber-500/30 rounded-lg text-2xs">
              <div class="flex items-center gap-1.5 text-amber-700 dark:text-amber-300 font-medium truncate mr-1">
                <AlertTriangle class="size-3 shrink-0" />
                <span>{{ t('map.anchors.activeTickets', { count: activeStationSla.openTickets }) }}</span>
              </div>
              <span class="font-mono font-bold text-amber-600 dark:text-amber-400 shrink-0">{{ activeStationSla.earliestDueText }}</span>
            </div>
          </div>
          <CardContent ref="sidebarScrollContainer" class="p-0 overflow-y-auto flex-1 bg-muted/10">
            <div v-if="anchorsFirstLoad" class="divide-y divide-border/60" role="status" aria-busy="true" data-testid="map-anchors-skeleton">
              <span class="sr-only">{{ t('map.anchors.loading') }}</span>
              <div v-for="i in 6" :key="i" class="p-4 space-y-2">
                <div class="flex justify-between items-center gap-3">
                  <Skeleton class="h-3.5" :class="skeletonWidth(i)" />
                  <Skeleton class="h-4 w-14 shrink-0" />
                </div>
                <Skeleton class="h-3 w-24" />
              </div>
            </div>
            <div v-else-if="pinnedAssets.length === 0" class="p-10 text-center">
              <MapPinIcon class="size-5 shrink-0 text-muted-foreground" />
              <p class="text-xs font-medium text-muted-foreground">{{ t('map.anchors.empty') }}</p>
              <p class="text-2xs text-muted-foreground/70 mt-1">{{ t('map.anchors.emptyHint') }}</p>
            </div>
            <div v-else class="divide-y divide-border/60">
              <div
                v-for="asset in pinnedAssets"
                :key="asset.id"
                :id="`pinned-asset-${asset.id}`"
                :data-asset-id="asset.id"
                :data-handle="asset.handle"
                :ref="(el) => setAssetItemRef(asset.id, el)"
                @click="selectAsset(asset)"
                @contextmenu="handlePinnedAssetContextMenu(asset, $event)"
                :class="(activePin === asset.handle || selectedAssetId === asset.id) ? 'bg-muted border-l-2 border-l-indigo-600 ring-1 ring-indigo-500/20' : 'hover:bg-muted/50'"
                class="p-4 transition-colors cursor-pointer group"
              >
                <div class="flex justify-between items-start mb-1">
                  <p class="text-xs font-semibold text-foreground group-hover:text-indigo-600 dark:group-hover:text-indigo-300 transition-colors">{{ asset.name }}</p>
                  <span class="text-2xs font-medium px-1.5 py-0.5 bg-muted text-indigo-700 dark:text-indigo-400 border border-border rounded">{{ asset.type === 'Client PC' ? t('map.anchors.clientPc') : t('map.anchors.machine') }}</span>
                </div>
                <div class="flex items-center justify-between mt-1">
                  <span class="text-2xs font-mono text-muted-foreground group-hover:text-foreground transition-colors">{{ t('map.anchors.ref', { handle: asset.handle }) }}</span>
                  <MonitorIcon v-if="asset.type === 'Client PC'" class="size-3.5 text-muted-foreground" />
                  <Cpu v-else class="size-3.5 text-muted-foreground" />
                </div>
              </div>
            </div>
          </CardContent>
        </Card>
      </div>
    </div>

    <!-- Mapping Overlay Dialog -->
    <DashboardMapPinningDialog
      v-model:open="isPinningDialogOpen"
      :handle="activePin || ''"
      :object-name="activeBlockName || ''"
      :machines="stations"
      :clients="controllers"
      :initial-type="activePinType"
      :initial-id="activePinEntityId"
      :initial-associations="activePinAssociations"
      @pin="handlePinUpdate"
    />
  </div>
</template>
