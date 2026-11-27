<script setup lang="ts">
import { onReconnectRefresh } from '~/composables/useConnectivity'
import { ref, computed, onMounted, watch } from 'vue'
import { useRoute } from 'vue-router'
import {
  Boxes,
  Cpu,
  Layers,
  Bot,
  Search,
  LayoutGrid,
  List,
  ShieldAlert,
  Send,
  CheckCircle2,
  AlertTriangle,
  SlidersHorizontal,
  Plus,
  Network,
  Truck
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import InventoryTable from '~/components/dashboard/InventoryTable.vue'
import ListEmptyState from '~/components/common/ListEmptyState.vue'
import InventoryCardGrid from '~/components/inventory/InventoryCardGrid.vue'
import StationPhysicalView from '~/components/inventory/StationPhysicalView.vue'
import AssetDetailInspector from '~/components/inventory/AssetDetailInspector.vue'
import AssetIntakeDrawer from '~/components/inventory/AssetIntakeDrawer.vue'
import AssetTemplatesManager from '~/components/inventory/AssetTemplatesManager.vue'
import PartProvisioningStation from '~/components/inventory/PartProvisioningStation.vue'
import SparePartsPolicyManager from '~/components/inventory/SparePartsPolicyManager.vue'
import MachineDocumentImportModal from '~/components/inventory/MachineDocumentImportModal.vue'
import { toast } from 'vue-sonner'
import { fetchErrorMessage, fetchErrorStatus } from '~/utils/fetchError'
import { usePartsInventory } from '~/composables/usePartsInventory'
import { useInventoryLive } from '~/composables/useInventoryLive'
import { useInventoryRegistry, REGISTRY_PAGE_SIZE, type RegistryFilters } from '~/composables/useInventoryRegistry'
import { useInitialLoad } from '~/composables/useInitialLoad'
import type { InventoryPart, MachineDocumentImportResult } from '~/types/inventory'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

definePageMeta({
  layout: 'shadcn-dashboard'
})

const {
  parts,
  spareParts,
  templates,
  sparePartsReport,
  activeCurrency,
  fetchParts,
  logPart,
  usePart,
  editPart,
  bulkLogParts,
  fetchTemplates,
  fetchSpareParts
} = usePartsInventory()

const currencies = ['EUR', 'USD', 'HUF'] as const
type PageCurrency = (typeof currencies)[number]
/** EUR-based display rates for the currencies this page offers. */
const EXCHANGE_RATES: Record<PageCurrency, number> = { EUR: 1.0, USD: 1.08, HUF: 400 }
const isPageCurrency = (curr: string): curr is PageCurrency => (currencies as readonly string[]).includes(curr)
const setCurrency = (curr: PageCurrency) => {
  activeCurrency.value = curr
}
/**
 * The shared inventory currency can hold codes this page has no rate for (GBP); those
 * fall back to EUR so the label always matches the converted amounts.
 */
const displayCurrency = computed<PageCurrency>(() => (isPageCurrency(activeCurrency.value) ? activeCurrency.value : 'EUR'))
const exchangeRate = computed(() => EXCHANGE_RATES[displayCurrency.value])

const { onInventoryUpdate } = useInventoryLive()

// Section Switcher
type InventorySection = 'registry' | 'templates' | 'provisioning' | 'policy'
const activeSection = ref<InventorySection>('registry')

// Layout Mode inside Registry: Table, Card Grid, or Physical Station Schematic
const layoutMode = ref<'table' | 'grid' | 'schematic'>('table')

// Master-Detail Inspector State (Zero Modal Pop-ups)
const selectedPart = ref<InventoryPart | null>(null)
const inspectorActiveTab = ref<'overview' | 'dispatch' | 'edit' | 'audit'>('overview')

// Unified Intake Workbench Drawer State (Replaces scattered modals)
const showIntakeDrawer = ref(false)

// SolarWinds-style Rollup Status Filters
type RollupFilter = 'all' | 'optimal' | 'low' | 'depleted' | 'serialized' | 'bulk'
const activeRollup = ref<RollupFilter>('all')

// Search & Classification Filters
const classification = ref<'all' | 'hardware' | 'software'>('all')
// Seeded from ?query= so a search submitted from the global search lands pre-filtered
const route = useRoute()
const searchQuery = ref(typeof route.query.query === 'string' ? route.query.query : '')
watch(() => route.query.query, (q) => {
  if (typeof q !== 'string') return
  searchQuery.value = q
  if (q) placement.value = 'all'
})
// Where the items are: in stock by default (the spares a technician can take). `?placement=` sets it; a
// search arriving from the global search (`?query=`) starts on every placement, so an installed part is found.
type PlacementFilter = 'in_stock' | 'in_machine' | 'all'
const PLACEMENTS: PlacementFilter[] = ['in_stock', 'in_machine', 'all']
const initialPlacement = (): PlacementFilter => {
  const asked = route.query.placement
  if (typeof asked === 'string' && (PLACEMENTS as string[]).includes(asked)) return asked as PlacementFilter
  return typeof route.query.query === 'string' && route.query.query ? 'all' : 'in_stock'
}
const placement = ref<PlacementFilter>(initialPlacement())
const placementOptions = computed(() => [
  ['in_stock', t('inventory.page.placementInStock')],
  ['in_machine', t('inventory.page.placementInMachine')],
  ['all', t('inventory.page.placementAll')]
] as const)
// Search is sent to the server: debounced so typing does not request a page per keystroke.
const SEARCH_DEBOUNCE_MS = 250
const debouncedSearch = ref(searchQuery.value)
let searchTimer: ReturnType<typeof setTimeout> | null = null
watch(searchQuery, (q) => {
  if (searchTimer) clearTimeout(searchTimer)
  searchTimer = setTimeout(() => { debouncedSearch.value = q }, SEARCH_DEBOUNCE_MS)
})

// The registry is paged by the server (GET /api/inventory/registry): filters, search, rollup counts
// and sorting run there; the table asks for the pages its window needs.
const ROLLUP_FACETS: Record<RollupFilter, Pick<RegistryFilters, 'stockAlert' | 'trackingType'>> = {
  all: {},
  optimal: { stockAlert: 'optimal' },
  low: { stockAlert: 'low_stock' },
  depleted: { stockAlert: 'out_of_stock' },
  serialized: { trackingType: 'serialized' },
  bulk: { trackingType: 'bulk' }
}
const registryFilters = computed<RegistryFilters>(() => ({
  q: debouncedSearch.value.trim() || undefined,
  category: classification.value === 'all' ? undefined : classification.value,
  placement: placement.value === 'all' ? undefined : placement.value,
  ...ROLLUP_FACETS[activeRollup.value]
}))
const registry = useInventoryRegistry(registryFilters, activeCurrency)
const registryRows = registry.rows
// The table and card grid show their skeletons in the server render and until the first page settles.
const { showSkeleton: registryFirstLoad, track: trackInitialLoad } = useInitialLoad(() => registryRows.value.length > 0)
const loading = computed(() => registry.loading.value || registryFirstLoad.value)
// A search, class, rollup or "installed" filter narrows the list; the default "in stock" view does not count, so a
// new organisation's empty registry says what to do next instead of "no match".
const hasRegistryFilters = computed(() => !!debouncedSearch.value.trim() || classification.value !== 'all' || activeRollup.value !== 'all' || placement.value === 'in_machine')
const registryEmpty = computed(() => !loading.value && !registry.error.value && registry.total.value === 0 && !hasRegistryFilters.value)

/** The whole part (supplier, catalogue template, metadata): registry rows carry what the table shows. */
const loadFullPart = async (id: string): Promise<InventoryPart | null> => {
  try {
    const res = await $fetch<{ part: InventoryPart }>(`/api/inventory/parts/${encodeURIComponent(id)}`, { params: { currency: activeCurrency.value } })
    return res?.part ?? null
  } catch {
    return null
  }
}

/** Shows `part` at once and replaces it with the whole record when that arrives (unless another was picked). */
const selectPart = (part: InventoryPart, tab: typeof inspectorActiveTab.value) => {
  selectedPart.value = part
  inspectorActiveTab.value = tab
  void loadFullPart(part.id).then((full) => {
    if (full && selectedPart.value?.id === full.id) selectedPart.value = full
  })
}

// Row/Card selection handler
const handleSelectPart = (part: any) => selectPart(part, 'overview')

// Schematic node click handler
const handleSchematicComponentSelect = async (node: any) => {
  const loaded = registryRows.value.find(p => p.customIdentifier === node.code || p.id === node.installedPartId)
  // Only real inventory records open the inspector; the schematic shows its own summary for
  // hardware that is not an inventory record (e.g. controllers).
  const found = loaded || (node.installedPartId ? await loadFullPart(String(node.installedPartId)) : null)
  if (!found) return
  selectPart(found, 'overview')
}

// Inline action dispatchers (delegated to Master-Detail Inspector)
const handleRowDispatch = (part: any) => selectPart(part, 'dispatch')
const handleRowEdit = (part: any) => selectPart(part, 'edit')
const handleRowAudit = (part: any) => selectPart(part, 'audit')

/** After a change of one part: its row in the window and the inspector show the stored state. */
const refreshPart = async (id: string) => {
  await registry.applyChange({ itemIds: [id], sources: [] })
  const full = await loadFullPart(id)
  if (full && selectedPart.value?.id === id) selectedPart.value = full
}

// Action handlers from inspector & drawer
const handleExecuteUsePart = async (data: any) => {
  await usePart(data.partId, data.costCenter, data.quantity)
  await refreshPart(data.partId)
}

const handleExecuteEditPart = async (updatedPart: any) => {
  await editPart(updatedPart.id, updatedPart)
  await refreshPart(updatedPart.id)
}

/** Why the backend refused an intake: 403 for an account without an organisation, 400 for a bad field. */
const reportIntakeRefusal = (caught: unknown) => {
  toast.error(fetchErrorStatus(caught) === 403
    ? fetchErrorMessage(caught, t('inventory.page.noOrganisation'))
    : fetchErrorMessage(caught, t('inventory.page.notSaved')))
}

const handleSinglePartLogged = async (newPart: any) => {
  let created: any
  try {
    created = await logPart(newPart)
  } catch (caught) {
    reportIntakeRefusal(caught)
    return
  }
  showIntakeDrawer.value = false
  await registry.reload()
  // The saved part (backend id, reserved identifier), not the drawer's draft.
  if (created?.id) selectPart(created, 'overview')
}

// Machine document import (ChatGPT / BOM -> backend machine-import, previewed by a dry run first).
const showMachineImport = ref(false)
const handleMachineImported = async (result: MachineDocumentImportResult) => {
  const machine = result.machines?.[0]
  toast.success(t('inventory.page.imported', {
    machine: machine?.name || t('inventory.page.theMachine'),
    created: result.partsCreated,
    updated: result.partsUpdated,
    unchanged: result.partsUnchanged
  }))
  await registry.reload()
}

const handleBatchPartsLogged = async (batchParts: any[]) => {
  try {
    await bulkLogParts(batchParts)
  } catch (caught) {
    // The batch stops at the refused row; the rows before it are saved.
    reportIntakeRefusal(caught)
    await registry.reload()
    return
  }
  showIntakeDrawer.value = false
  await registry.reload()
}

// Rollup counts: the server's, over the search and class filter (not the rollup facet itself).
const rollupCounts = computed(() => {
  const r = registry.rollups.value
  return { all: r.all, optimal: r.optimal, low: r.lowStock, depleted: r.outOfStock, serialized: r.serialized, bulk: r.bulk }
})

// The card grid shows the loaded pages and loads more on request (the table loads its window itself).
const loadMoreCards = () => registry.ensureLoaded(registryRows.value.length + REGISTRY_PAGE_SIZE)

onMounted(() => {
  // The registry shows as soon as its first page arrives; templates and spare parts (other tabs, the
  // intake drawer) load alongside without holding the table back. Both catch their own errors.
  void fetchTemplates()
  void fetchSpareParts()
  void trackInitialLoad(registry.reload())
})
onReconnectRefresh(() => registry.reload())

watch(activeSection, async (sec) => {
  if (sec === 'templates') {
    await fetchTemplates()
  } else if (sec === 'policy') {
    await fetchSpareParts()
  } else if (sec === 'registry') {
    await registry.reload(Math.max(REGISTRY_PAGE_SIZE, registryRows.value.length))
  } else if (sec === 'provisioning') {
    // The provisioning station searches the whole parts list.
    await fetchParts()
  }
})

onInventoryUpdate((change) => {
  // The registry refetches its loaded window only when the change concerns it, else just the counts.
  void registry.applyChange(change)
  if (activeSection.value === 'provisioning') void fetchParts()
})
</script>

<template>
  <div class="space-y-5 pb-12">
    <!-- Top Header & Consolidated Industrial Action Bar (No Random Buttons!) -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4">
      <div>
        <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-2">
          <Boxes class="w-6 h-6 text-primary" />
          <span>{{ t('nav.items.inventory') }}</span>
        </h1>
        <p class="text-xs text-muted-foreground mt-0.5">
          {{ t('inventory.page.subtitle') }}
        </p>
      </div>

      <!-- Wraps on a phone instead of pushing the last actions off-screen. -->
      <div class="flex flex-wrap items-center gap-2.5">
        <!-- Currency Selector -->
        <div class="flex items-center p-0.5 bg-muted/40 border border-border rounded-lg">
          <button
            v-for="curr in currencies"
            :key="curr"
            type="button"
            @click="setCurrency(curr)"
            class="px-2 py-0.5 text-xs font-mono font-bold rounded-md transition-colors cursor-pointer"
            :class="displayCurrency === curr ? 'bg-background text-foreground' : 'text-muted-foreground hover:text-foreground'"
          >
            {{ curr }}
          </button>
        </div>

        <NuxtLink to="/dashboard/inventory/suppliers" data-testid="inventory-suppliers-link">
          <Button size="sm" variant="outline" class="h-8 text-xs gap-1.5 cursor-pointer border-border">
            <Truck class="w-3.5 h-3.5" />
            <span>{{ t('nav.items.suppliers') }}</span>
          </Button>
        </NuxtLink>

        <!-- Ingest & Intake Asset (Full Page or In-Page Workbench Drawer) -->
        <NuxtLink to="/dashboard/inventory/new">
          <Button
            size="sm"
            class="h-8 text-xs gap-1.5 bg-primary text-primary-foreground hover:bg-primary/90 font-bold cursor-pointer"
          >
            <Plus class="w-3.5 h-3.5" />
            <span>{{ t('inventory.page.intake') }}</span>
          </Button>
        </NuxtLink>

        <Button
          size="sm"
          variant="outline"
          @click="showIntakeDrawer = true"
          class="h-8 text-xs gap-1.5 cursor-pointer border-border"
          :title="t('inventory.page.quickDrawerTitle')"
        >
          <SlidersHorizontal class="w-3.5 h-3.5 text-primary" />
          <span class="hidden sm:inline">{{ t('inventory.page.quickDrawer') }}</span>
        </Button>

        <Button
          size="sm"
          variant="outline"
          @click="showMachineImport = true"
          class="h-8 text-xs gap-1.5 cursor-pointer border-border"
          :title="t('inventory.page.machineImportTitle')"
          data-testid="open-machine-import"
        >
          <Bot class="w-3.5 h-3.5 text-emerald-500" />
          <span class="hidden sm:inline">{{ t('inventory.page.machineImport') }}</span>
        </Button>
      </div>
    </div>

    <!-- SolarWinds-style Rollup Status Filter Bar (Immediate Filtering, Zero Overlays) -->
    <div class="flex flex-wrap items-center gap-2 p-1.5 bg-muted/20 border border-border rounded-lg">
      <button
        type="button"
        @click="activeRollup = 'all'"
        class="px-3 py-1.5 rounded-lg text-xs font-medium transition-colors flex items-center gap-1.5 cursor-pointer"
        :class="activeRollup === 'all' ? 'bg-background text-foreground font-bold border border-border' : 'text-muted-foreground hover:text-foreground'"
      >
        <span>{{ t('inventory.rollup.all') }}</span>
        <Badge variant="outline" class="text-xs px-1 py-0 font-mono">{{ rollupCounts.all }}</Badge>
      </button>

      <button
        type="button"
        @click="activeRollup = 'optimal'"
        class="px-3 py-1.5 rounded-lg text-xs font-medium transition-colors flex items-center gap-1.5 cursor-pointer"
        :class="activeRollup === 'optimal' ? 'bg-emerald-950/40 text-emerald-400 border border-emerald-500/40 font-bold' : 'text-muted-foreground hover:text-emerald-400'"
      >
        <CheckCircle2 class="w-3.5 h-3.5 text-emerald-400" />
        <span>{{ t('inventory.rollup.optimal') }}</span>
        <Badge variant="outline" class="text-xs px-1 py-0 font-mono border-emerald-500/30 text-emerald-400">{{ rollupCounts.optimal }}</Badge>
      </button>

      <button
        type="button"
        @click="activeRollup = 'low'"
        class="px-3 py-1.5 rounded-lg text-xs font-medium transition-colors flex items-center gap-1.5 cursor-pointer"
        :class="activeRollup === 'low' ? 'bg-amber-950/40 text-amber-400 border border-amber-500/40 font-bold' : 'text-muted-foreground hover:text-amber-400'"
      >
        <AlertTriangle class="w-3.5 h-3.5 text-amber-400" />
        <span>{{ t('inventory.rollup.low') }}</span>
        <Badge variant="outline" class="text-xs px-1 py-0 font-mono border-amber-500/30 text-amber-400">{{ rollupCounts.low }}</Badge>
      </button>

      <button
        type="button"
        @click="activeRollup = 'depleted'"
        class="px-3 py-1.5 rounded-lg text-xs font-medium transition-colors flex items-center gap-1.5 cursor-pointer"
        :class="activeRollup === 'depleted' ? 'bg-rose-950/40 text-rose-400 border border-rose-500/40 font-bold' : 'text-muted-foreground hover:text-rose-400'"
      >
        <ShieldAlert class="w-3.5 h-3.5 text-rose-400" />
        <span>{{ t('inventory.rollup.depleted') }}</span>
        <Badge variant="outline" class="text-xs px-1 py-0 font-mono border-rose-500/30 text-rose-400">{{ rollupCounts.depleted }}</Badge>
      </button>

      <div class="h-4 w-px bg-border mx-1" />

      <button
        type="button"
        @click="activeRollup = 'serialized'"
        class="px-3 py-1.5 rounded-lg text-xs font-medium transition-colors flex items-center gap-1.5 cursor-pointer"
        :class="activeRollup === 'serialized' ? 'bg-primary/20 text-primary border border-primary/40 font-bold' : 'text-muted-foreground hover:text-foreground'"
      >
        <Cpu class="w-3.5 h-3.5 text-primary" />
        <span>{{ t('inventory.rollup.serialized') }}</span>
        <Badge variant="outline" class="text-xs px-1 py-0 font-mono">{{ rollupCounts.serialized }}</Badge>
      </button>

      <button
        type="button"
        @click="activeRollup = 'bulk'"
        class="px-3 py-1.5 rounded-lg text-xs font-medium transition-colors flex items-center gap-1.5 cursor-pointer"
        :class="activeRollup === 'bulk' ? 'bg-cyan-950/40 text-cyan-400 border border-cyan-500/40 font-bold' : 'text-muted-foreground hover:text-cyan-400'"
      >
        <Layers class="w-3.5 h-3.5 text-cyan-400" />
        <span>{{ t('inventory.rollup.bulk') }}</span>
        <Badge variant="outline" class="text-xs px-1 py-0 font-mono">{{ rollupCounts.bulk }}</Badge>
      </button>
    </div>

    <!-- Section Navigation Tabs -->
    <div class="flex items-center gap-1 border-b border-border pb-1 overflow-x-auto">
      <button
        type="button"
        @click="activeSection = 'registry'"
        class="px-3.5 py-1.5 text-xs font-medium rounded-lg transition-colors flex items-center gap-2 cursor-pointer"
        :class="activeSection === 'registry' ? 'bg-primary text-primary-foreground font-semibold' : 'text-muted-foreground hover:text-foreground hover:bg-muted/50'"
      >
        <Boxes class="w-3.5 h-3.5" />
        <span>{{ t('inventory.tabs.registry') }}</span>
        <Badge variant="outline" class="text-xs px-1 py-0 font-mono" data-testid="registry-total">{{ registry.total.value }}</Badge>
      </button>

      <button
        type="button"
        @click="activeSection = 'templates'"
        class="px-3.5 py-1.5 text-xs font-medium rounded-lg transition-colors flex items-center gap-2 cursor-pointer"
        :class="activeSection === 'templates' ? 'bg-primary text-primary-foreground font-semibold' : 'text-muted-foreground hover:text-foreground hover:bg-muted/50'"
      >
        <Layers class="w-3.5 h-3.5" />
        <span>{{ t('inventory.tabs.templates') }}</span>
        <Badge variant="outline" class="text-xs px-1 py-0 font-mono">{{ templates?.length || 0 }}</Badge>
      </button>

      <button
        type="button"
        @click="activeSection = 'provisioning'"
        class="px-3.5 py-1.5 text-xs font-medium rounded-lg transition-colors flex items-center gap-2 cursor-pointer"
        :class="activeSection === 'provisioning' ? 'bg-primary text-primary-foreground font-semibold' : 'text-muted-foreground hover:text-foreground hover:bg-muted/50'"
      >
        <Send class="w-3.5 h-3.5" />
        <span>{{ t('inventory.tabs.provisioning') }}</span>
      </button>

      <button
        type="button"
        @click="activeSection = 'policy'"
        class="px-3.5 py-1.5 text-xs font-medium rounded-lg transition-colors flex items-center gap-2 cursor-pointer"
        :class="activeSection === 'policy' ? 'bg-primary text-primary-foreground font-semibold' : 'text-muted-foreground hover:text-foreground hover:bg-muted/50'"
      >
        <ShieldAlert class="w-3.5 h-3.5" />
        <span>{{ t('inventory.tabs.policy') }}</span>
      </button>
    </div>

    <!-- Section 1: Master-Detail Workstation Layout (Zero Pop-ups, 100% Context) -->
    <div v-if="activeSection === 'registry'" class="space-y-4">
      <!-- Search & Layout Controls Bar -->
      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3 p-3 bg-muted/20 border border-border rounded-lg">
        <!-- Search Input -->
        <div class="relative flex-1 max-w-sm">
          <Search class="absolute left-3 top-2.5 w-3.5 h-3.5 text-muted-foreground" />
          <Input
            v-model="searchQuery"
            :placeholder="t('inventory.page.searchPlaceholder')"
            class="pl-9 text-xs h-8 bg-card border-border"
          />
        </div>

        <div class="flex flex-wrap items-center gap-2">
          <!-- Placement Pill Filter: in stock (default) / installed in a machine / everything -->
          <div class="flex items-center p-0.5 bg-muted/40 border border-border rounded-lg text-xs" role="group" :aria-label="t('inventory.page.placement')" data-testid="placement-filter">
            <button
              v-for="option in placementOptions"
              :key="option[0]"
              type="button"
              :data-placement="option[0]"
              :aria-pressed="placement === option[0]"
              @click="placement = option[0]"
              class="px-2.5 py-1 rounded-md transition-colors cursor-pointer"
              :class="placement === option[0] ? 'bg-background text-foreground font-medium' : 'text-muted-foreground hover:text-foreground'"
            >
              {{ option[1] }}
            </button>
          </div>

          <!-- Classification Pill Filter -->
          <div class="flex items-center p-0.5 bg-muted/40 border border-border rounded-lg text-xs">
            <button
              type="button"
              @click="classification = 'all'"
              class="px-2.5 py-1 rounded-md transition-colors cursor-pointer"
              :class="classification === 'all' ? 'bg-background text-foreground font-medium' : 'text-muted-foreground hover:text-foreground'"
            >
              {{ t('inventory.page.allClasses') }}
            </button>
            <button
              type="button"
              @click="classification = 'hardware'"
              class="px-2.5 py-1 rounded-md transition-colors cursor-pointer"
              :class="classification === 'hardware' ? 'bg-background text-foreground font-medium' : 'text-muted-foreground hover:text-foreground'"
            >
              {{ t('inventory.category.Hardware') }}
            </button>
            <button
              type="button"
              @click="classification = 'software'"
              class="px-2.5 py-1 rounded-md transition-colors cursor-pointer"
              :class="classification === 'software' ? 'bg-background text-foreground font-medium' : 'text-muted-foreground hover:text-foreground'"
            >
              {{ t('inventory.category.Software') }}
            </button>
          </div>

          <!-- Layout Switcher: Table vs Cards vs Schematic -->
          <div class="flex items-center p-0.5 bg-muted/40 border border-border rounded-lg">
            <button
              type="button"
              @click="layoutMode = 'table'"
              class="p-1.5 rounded-md transition-colors cursor-pointer"
              :class="layoutMode === 'table' ? 'bg-background text-foreground' : 'text-muted-foreground hover:text-foreground'"
              :title="t('inventory.page.viewTable')"
            >
              <List class="w-3.5 h-3.5" />
            </button>
            <button
              type="button"
              @click="layoutMode = 'grid'"
              class="p-1.5 rounded-md transition-colors cursor-pointer"
              :class="layoutMode === 'grid' ? 'bg-background text-foreground' : 'text-muted-foreground hover:text-foreground'"
              :title="t('inventory.page.viewGrid')"
            >
              <LayoutGrid class="w-3.5 h-3.5" />
            </button>
            <button
              type="button"
              @click="layoutMode = 'schematic'"
              class="p-1.5 rounded-md transition-colors cursor-pointer"
              :class="layoutMode === 'schematic' ? 'bg-background text-foreground text-primary' : 'text-muted-foreground hover:text-foreground'"
              :title="t('inventory.page.viewSchematic')"
            >
              <Network class="w-3.5 h-3.5" />
            </button>
          </div>
        </div>
      </div>

      <!-- MASTER-DETAIL DUAL-PANE WORKSTATION CONTAINER -->
      <div class="grid grid-cols-12 gap-5 items-start">
        <!-- Master Pane: Schematic, Data Table, or Cards -->
        <div
          class="transition-colors duration-200"
          :class="selectedPart ? 'col-span-12 lg:col-span-7 xl:col-span-8' : 'col-span-12'"
        >
          <!-- Nothing in the registry yet (new organisation, or none): the next step -->
          <ListEmptyState
            v-if="registryEmpty && layoutMode !== 'schematic'"
            :noun="t('inventory.page.emptyNoun')"
            :next-step="t('inventory.page.emptyNextStep')"
          >
            <Button as-child size="sm" class="h-8 text-xs"><NuxtLink to="/dashboard/inventory/new">{{ t('inventory.page.intake') }}</NuxtLink></Button>
          </ListEmptyState>

          <!-- 1. Physical Cell Schematic Mode -->
          <StationPhysicalView
            v-else-if="layoutMode === 'schematic'"
            :active-component-id="selectedPart?.id"
            @select-component="handleSchematicComponentSelect"
          />

          <!-- 2. Dense Table View Mode -->
          <InventoryTable
            v-else-if="layoutMode === 'table'"
            :items="registryRows"
            :total-count="registry.total.value"
            :loading="loading"
            :active-currency="displayCurrency"
            :exchange-rate="exchangeRate"
            :selected-id="selectedPart?.id"
            @select="handleSelectPart"
            @use="handleRowDispatch"
            @edit="handleRowEdit"
            @audit="handleRowAudit"
            @need-rows="registry.ensureLoaded"
          />

          <!-- 3. Card Grid View Mode -->
          <template v-else>
            <InventoryCardGrid
              :items="registryRows"
              :loading="loading"
              :active-currency="displayCurrency"
              :exchange-rate="exchangeRate"
              :selected-id="selectedPart?.id"
              @select-item="handleSelectPart"
              @use-item="handleRowDispatch"
              @edit-item="handleRowEdit"
              @audit-item="handleRowAudit"
            />
            <div v-if="registry.hasMore.value" class="flex justify-center pt-3">
              <Button size="sm" variant="outline" class="h-8 text-xs" data-testid="registry-load-more" @click="loadMoreCards">
                {{ t('inventory.page.showMore', { count: registry.total.value - registryRows.length }) }}
              </Button>
            </div>
          </template>
        </div>

        <!-- Detail Inspector Pane: SolarWinds-style Contextual Inspector (Zero Pop-ups!) -->
        <div
          v-if="selectedPart"
          class="col-span-12 lg:col-span-5 xl:col-span-4 sticky top-4 border border-border rounded-lg overflow-hidden bg-card"
        >
          <AssetDetailInspector
            :part="selectedPart"
            :currency="displayCurrency"
            :exchange-rate="exchangeRate"
            @close="selectedPart = null"
            @use-part="handleExecuteUsePart"
            @edit-part="handleExecuteEditPart"
          />
        </div>
      </div>
    </div>

    <!-- Section 2: Blueprint Templates -->
    <div v-else-if="activeSection === 'templates'">
      <AssetTemplatesManager
        :templates="templates"
        @refresh="fetchTemplates"
      />
    </div>

    <!-- Section 3: Provisioning Station -->
    <div v-else-if="activeSection === 'provisioning'">
      <PartProvisioningStation
        :parts="parts"
        @scan-requested="showIntakeDrawer = true"
      />
    </div>

    <!-- Section 4: Spares Policy & SLA -->
    <div v-else-if="activeSection === 'policy'">
      <SparePartsPolicyManager
        :spare-parts="spareParts"
        :reporting="sparePartsReport"
        @refresh="fetchSpareParts"
      />
    </div>

    <!-- ==================== UNIFIED INTAKE WORKBENCH (SLIDE-IN DRAWER, ZERO OVERLAYS) ==================== -->
    <AssetIntakeDrawer
      :open="showIntakeDrawer"
      :templates="templates"
      @close="showIntakeDrawer = false"
      @part-logged="handleSinglePartLogged"
      @bulk-logged="handleBatchPartsLogged"
    />

    <MachineDocumentImportModal
      :open="showMachineImport"
      @update:open="showMachineImport = $event"
      @imported="handleMachineImported"
    />
  </div>
</template>
