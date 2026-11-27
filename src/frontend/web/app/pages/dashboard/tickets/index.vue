<script setup lang="ts">
import { onReconnectRefresh } from '~/composables/useConnectivity'
import { ref, computed, watch, defineAsyncComponent, onMounted, nextTick } from 'vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import { useRouter, useRoute } from 'vue-router'
import {
  Plus,
  Camera,
  WifiOff,
  LayoutList,
  Columns,
  QrCode,
  Users,
  FolderTree,
  History,
  Wrench,
  Filter,
  X,
  FileText,
  Tv,
  SlidersHorizontal,
  Palette,
  Columns2,
  ChevronDown,
  ChevronUp
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import {
  DropdownMenu,
  DropdownMenuTrigger,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuSub,
  DropdownMenuSubTrigger,
  DropdownMenuSubContent,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem
} from '~/components/ui/dropdown-menu'
import TicketPersonalHeader from '~/components/tickets/TicketPersonalHeader.vue'
import LineStopAlarmBanner from '~/components/tickets/LineStopAlarmBanner.vue'
import TicketMetricsOverview from '~/components/tickets/TicketMetricsOverview.vue'
import TicketList from '~/components/tickets/TicketList.vue'
import TicketKanbanBoard from '~/components/tickets/TicketKanbanBoard.vue'
import TicketResolvedLog from '~/components/tickets/TicketResolvedLog.vue'
import TagFilterBar from '~/components/tickets/TagFilterBar.vue'
import { statusChangeErrorMessage } from '~/utils/taskTracking'
import TicketDetailWorkbench from '~/components/tickets/TicketDetailWorkbench.vue'
import TicketResolveDialog from '~/components/tickets/TicketResolveDialog.vue'
import MachineQrModal from '~/components/tickets/MachineQrModal.vue'

const QrScanner = defineAsyncComponent(() => import('~/components/ui/qr-scanner/QrScanner.vue'))
import { useMaintenance } from '~/composables/useMaintenance'
import { useStations } from '~/composables/useStations'
import {
  parseTicketsQuery,
  normalizeTicketsDeepLink,
  filterTicketsByDeepLink,
  describeStationFilter,
  newTicketLocation
} from '~/utils/deepLinkQueries'
import { parseTicketsViewState, ticketsViewQuery, sameQuery, type TicketsMetricFilter } from '~/utils/ticketsViewState'
import { parseQrUri } from '~/utils/qrActionGenerator'
import { authClient } from '~/utils/auth-client'
import type { MaintenanceTicket, TicketStatus, PendingReason } from '~/types/maintenance'
import { toast } from 'vue-sonner'
import { fetchErrorMessage } from '~/utils/fetchError'
import { TICKET_SERVER_PAGING_THRESHOLD } from '~/composables/useTicketPages'
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// i18n: every user-visible text goes through t()
// i18n-allow: SLA
const { t } = useAppI18n()

const router = useRouter()
const route = useRoute()
// Subscribe once at setup; calling useSession() in a handler re-subscribes and reads before the session loaded.
const authSession = authClient.useSession?.()

const {
  tickets,
  metrics,
  selectedTicket,
  isLoading,
  pendingOfflineCount,
  fetchTickets,
  updateStatus,
  setPending,
  escalateTicket,
  resolveEscalation,
  reserveTicket,
  qrPickup,
  loadError
} = useMaintenance()

// ── View Modes & Layout ────────────────────────────────────────────────────
// View, search, tags, metric filter and split mode start from the URL and are written back to it
// (`router.replace`), so Back from a ticket, a reload or a shared link returns to the same board.
const initialView = parseTicketsViewState(route.query)
const activeViewMode = ref<'list' | 'kanban' | 'resolved'>(initialView.view)
const fillMode = ref<'outline' | 'semi-filled' | 'filled'>('semi-filled')
const splitView = ref(initialView.split)
const searchText = ref(initialView.search)
/**
 * The side panel opens on a ticket click in Split mode and always on the kanban board (a card opens
 * beside the board instead of leaving it); the list without Split opens the full ticket page.
 */
const panelMode = computed(() => splitView.value || activeViewMode.value === 'kanban')

// ── Summary (metric tiles and stoppage analytics) ──────────────────────────
// Collapsed to one line by default so the list starts near the top; the choice is remembered per browser.
const SUMMARY_STORAGE_KEY = 'heimdall.tickets.summaryOpen'
const showSummary = ref(false)
onMounted(() => {
  try {
    showSummary.value = localStorage.getItem(SUMMARY_STORAGE_KEY) === '1'
  } catch {
    // Blocked storage: the summary stays collapsed.
  }
})
function toggleSummary() {
  showSummary.value = !showSummary.value
  try {
    localStorage.setItem(SUMMARY_STORAGE_KEY, showSummary.value ? '1' : '0')
  } catch {
    // The choice just does not survive a reload.
  }
}
const summaryOpenCount = computed(() =>
  (metrics.value?.openCount || 0) + (metrics.value?.inProgressCount || 0) + (metrics.value?.pendingCount || 0))

// ── Feature Flags ──────────────────────────────────────────────────────────

// ── Overlays & Tools (Zero Blocking Overlays) ──────────────────────────────
const showQrScanner = ref(false)
const showQrGeneratorModal = ref(false)

// ── Tag Filtering ──────────────────────────────────────────────────────────
const selectedTags = ref<string[]>(initialView.tags)

// ── Metric Filter from Hero Cards ──────────────────────────────────────────
const activeMetricFilter = ref<TicketsMetricFilter | null>(initialView.metric)

const activeMetricFilterLabel = computed(() => {
  switch (activeMetricFilter.value) {
    case 'open': return t('tickets.list.metricFilter.open')
    case 'critical': return t('tickets.list.metricFilter.critical')
    case 'pending': return t('tickets.list.metricFilter.pending')
    case 'escalated': return t('tickets.list.metricFilter.escalated')
    case 'overdue': return t('tickets.list.metricFilter.overdue')
    case 'resolved': return t('tickets.list.metricFilter.resolved')
    case 'sla': return t('tickets.list.metricFilter.sla')
    default: return ''
  }
})

const onMetricFilterChange = (filter: string | null) => {
  // TicketMetricsOverview only emits the metric keys above (or null).
  activeMetricFilter.value = filter as typeof activeMetricFilter.value
  if (filter === 'resolved') {
    activeViewMode.value = 'resolved'
  } else if (activeViewMode.value === 'resolved' && filter !== null) {
    activeViewMode.value = 'list'
  }
}

const clearMetricFilter = () => {
  activeMetricFilter.value = null
  if (activeViewMode.value === 'resolved') {
    activeViewMode.value = 'list'
  }
}

const resetPageFilters = () => {
  activeMetricFilter.value = null
  selectedTags.value = []
  searchText.value = ''
  activeViewMode.value = 'list'
  selectedTicket.value = null
  router.push('/dashboard/tickets')
  fetchTickets()
}

const availableTags = computed(() => {
  const set = new Set<string>()
  for (const t of tickets.value) {
    if (t.tags && Array.isArray(t.tags)) {
      for (const tag of t.tags) {
        set.add(tag)
      }
    }
  }
  return Array.from(set)
})

watch(() => [route.query, tickets.value], () => {
  const q = route.query
  if (q.create === 'true') {
    // replace: "back" from the form must not land on ?create=true and bounce forward again
    router.replace({
      path: '/dashboard/tickets/new',
      query: { ...route.query, create: undefined }
    })
    return
  }
  if (q.ticketId) {
    const match = tickets.value.find(t => t.id === q.ticketId)
    if (match) {
      selectedTicket.value = match
      if (!panelMode.value) {
        // replace: Back from the ticket must not land on ?ticketId= and bounce forward again
        router.replace(`/dashboard/tickets/${q.ticketId}`)
      }
    }
  }
}, { immediate: true })

// ── View state <-> URL ─────────────────────────────────────────────────────
const viewState = computed(() => ({
  view: activeViewMode.value,
  search: searchText.value,
  tags: selectedTags.value,
  metric: activeMetricFilter.value,
  split: splitView.value
}))

watch([viewState, panelMode, () => selectedTicket.value?.id ?? null], ([state, panel, openId], [, wasPanel]) => {
  const next = ticketsViewQuery(state, route.query)
  // The ticket open in the side panel is part of the URL; leaving panel mode closes it.
  if (panel && openId) next.ticketId = openId
  else if (panel || wasPanel) delete next.ticketId
  if (wasPanel && !panel) selectedTicket.value = null
  if (!sameQuery(route.query, next)) router.replace({ query: next })
})

// Navigation to the page with another query (the sidebar link, Back between two states) applies it.
watch(() => route.query, (query) => {
  const wanted = parseTicketsViewState(query)
  if (wanted.view !== activeViewMode.value) activeViewMode.value = wanted.view
  if (wanted.search !== searchText.value) searchText.value = wanted.search
  if (wanted.tags.join('\u0000') !== selectedTags.value.join('\u0000')) selectedTags.value = wanted.tags
  if (wanted.metric !== activeMetricFilter.value) activeMetricFilter.value = wanted.metric
  if (wanted.split !== splitView.value) splitView.value = wanted.split
  if (panelMode.value && !query.ticketId && selectedTicket.value) selectedTicket.value = null
})

// ── URL filters (?query= ?stationId= ?handle= ?team= ?technician=) ─────────────
// The station directory widens station / team matching to every identifier a station is known
// by; it is only loaded when such a filter is present.
const { stations, fetchStations } = useStations({ autoFetch: false })
const deepLink = computed(() => parseTicketsQuery(route.query))
const urlFilter = computed(() => normalizeTicketsDeepLink(deepLink.value, tickets.value, stations.value))
const needsStationDirectory = computed(() => !!(deepLink.value.stationId || deepLink.value.handle || deepLink.value.team))
const loadStationDirectory = () => {
  if (needsStationDirectory.value && stations.value.length === 0) fetchStations()
}
watch(needsStationDirectory, loadStationDirectory)

/** Active URL filters as removable chips (each lists the query keys it stands for). */
const urlFilterChips = computed(() => {
  const link = urlFilter.value
  const chips: Array<{ key: string; label: string; value: string; params: string[] }> = []
  if (link.stationId || link.handle) {
    chips.push({ key: 'station', label: t('tickets.list.chip.station'), value: describeStationFilter(link, stations.value), params: ['stationId', 'handle'] })
  }
  if (link.text) chips.push({ key: 'text', label: t('tickets.list.chip.text'), value: link.text, params: ['query', 'search', ...(deepLink.value.text ? [] : ['stationId'])] })
  if (link.team) chips.push({ key: 'team', label: t('tickets.list.chip.team'), value: link.team, params: ['team'] })
  if (link.technician) chips.push({ key: 'technician', label: t('tickets.list.chip.technician'), value: link.technician, params: ['technician'] })
  return chips
})

/** "Report Incident" starts on the station the list is narrowed to. */
const reportIncidentLocation = computed(() => newTicketLocation(urlFilter.value, stations.value))

const clearUrlFilter = (params: string[]) => {
  const query = { ...route.query }
  for (const key of params) delete query[key]
  router.replace({ query })
}

// Metric tiles and the board are skeletons in the server render and until the first load settles
// (tickets kept from an earlier visit show at once).
const { showSkeleton: ticketsFirstLoad, track: trackInitialLoad } = useInitialLoad(() => tickets.value.length > 0)

onMounted(async () => {
  loadStationDirectory()
  await trackInitialLoad(fetchTickets())
})
// Back online: re-read the list (the connectivity banner then says "Reconnected – refreshed").
onReconnectRefresh(() => fetchTickets())

// Large datasets: the list and the kanban columns read server pages, as long as no page-level filter
// (URL, tags, metric card) narrows the list - those are applied to the full list here.
const serverPaging = computed(() =>
  tickets.value.length > TICKET_SERVER_PAGING_THRESHOLD &&
  urlFilterChips.value.length === 0 &&
  selectedTags.value.length === 0 &&
  !activeMetricFilter.value)

const displayedTickets = computed(() => {
  let list = filterTicketsByDeepLink(tickets.value, urlFilter.value, stations.value)

  if (selectedTags.value.length > 0) {
    list = list.filter((t) => {
      if (!t.tags || !Array.isArray(t.tags)) return false
      return selectedTags.value.some(sel => t.tags!.includes(sel))
    })
  }

  if (activeMetricFilter.value) {
    switch (activeMetricFilter.value) {
      case 'open':
        list = list.filter(t => t.status === 'Open' || t.status === 'InProgress' || t.status === 'Pending')
        break
      case 'critical':
        list = list.filter(t => (t.priority || '').toLowerCase() === 'critical' || (t.priority || '').toLowerCase() === 'high')
        break
      case 'pending':
        list = list.filter(t => t.status === 'Pending')
        break
      case 'escalated':
        list = list.filter(t => t.isEscalated)
        break
      case 'overdue':
        list = list.filter(t => t.slaDueAt && new Date(t.slaDueAt).getTime() < Date.now() && t.status !== 'Resolved' && t.status !== 'Closed')
        break
      case 'resolved':
        list = list.filter(t => t.status === 'Resolved' || t.status === 'Closed')
        break
      case 'sla':
        list = list.filter(t => t.slaDueAt && new Date(t.slaDueAt).getTime() < Date.now())
        break
    }
  }

  return list
})

// ── Action Handlers ────────────────────────────────────────────────────────
const workbenchRef = ref<{ focus: () => void } | null>(null)
// The control that opened the side panel gets the focus back when the panel closes.
let panelOpener: HTMLElement | null = null

function onSelectTicket(tkt: MaintenanceTicket) {
  selectedTicket.value = tkt
  if (!panelMode.value) {
    router.push(`/dashboard/tickets/${tkt.id}`)
    return
  }
  if (typeof document !== 'undefined' && document.activeElement instanceof HTMLElement && document.activeElement !== document.body) {
    panelOpener = document.activeElement
  }
  nextTick(() => workbenchRef.value?.focus())
}

function closePanel() {
  selectedTicket.value = null
  const opener = panelOpener
  panelOpener = null
  nextTick(() => {
    if (opener && opener.isConnected) opener.focus()
  })
}

function onQrScanned(code: string) {
  showQrScanner.value = false

  // Try parsing as action URI
  const actionPayload = parseQrUri(code)
  if (actionPayload) {
    if (actionPayload.action === 'report-incident') {
      router.push({
        path: '/dashboard/tickets/new',
        query: {
          stationId: actionPayload.stationId || '',
          machineType: actionPayload.machineType || '',
          groupId: actionPayload.groupId || ''
        }
      })
      return
    } else if (actionPayload.action === 'view-ticket' && actionPayload.ticketId) {
      router.push(`/dashboard/tickets/${encodeURIComponent(actionPayload.ticketId)}`)
      return
    }
  }

  // Fallback: direct station ID
  router.push({
    path: '/dashboard/tickets/new',
    query: { stationId: code }
  })
}

/** A change the backend refused is rolled back by useMaintenance; the user reads why. */
// A refused close names the open linked tasks (closure gate, 409).
const reportRefusal = (fallback: string) => (caught: unknown) => {
  toast.error(statusChangeErrorMessage(caught, fallback))
}

/** The ticket a board move or quick action is resolving: resolving needs a closing note (`TicketResolveDialog`). */
const resolvingTicket = ref<Pick<MaintenanceTicket, 'id' | 'ticketNumber' | 'title'> | null>(null)

function onMoveStatus(ticketId: string, status: TicketStatus) {
  if (status === 'Resolved') {
    const ticket = displayedTickets.value.find(t => t.id === ticketId) ?? tickets.value.find(t => t.id === ticketId)
    if (ticket?.status !== 'Resolved') {
      resolvingTicket.value = ticket ?? { id: ticketId, ticketNumber: '', title: '' }
      return
    }
  }
  updateStatus(ticketId, status).catch(reportRefusal(t('tickets.list.statusNotSaved')))
}

async function onResolved() {
  toast.success(t('tickets.list.resolved'))
  resolvingTicket.value = null
  await fetchTickets()
}

/** The board refused a close itself (its linked tasks are still open, `blockingTaskCount`): no request, the reason. */
function onCloseRefused(_ticketId: string, message: string) {
  toast.warning(message)
}

function onSetPending(payload: { ticketId: string; reason: PendingReason; details?: string }) {
  setPending(payload.ticketId, payload.reason, payload.details).catch(reportRefusal(t('tickets.list.pendingNotSet')))
}

function onEscalateTicket(ticketId: string, reason: string) {
  escalateTicket(ticketId, reason)
}

function onResolveEscalation(ticketId: string) {
  resolveEscalation(ticketId)
}

async function onReserveTicket(ticketId: string) {
  const techName = authSession?.value?.data?.user?.name || 'On-Duty Tech'
  try {
    await reserveTicket(ticketId, techName)
  } catch (err) {
    // E.g. 409 TicketAlreadyClosed when the ticket was closed in the meantime; the list then shows its real state.
    toast.error(fetchErrorMessage(err, t('tickets.list.reserveFailed')))
  }
  await fetchTickets()
}

async function onPickupTicket(ticketId: string) {
  const techName = authSession?.value?.data?.user?.name || 'On-Duty Tech'
  try {
    await qrPickup(ticketId, techName)
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tickets.list.pickupFailed')))
  }
  await fetchTickets()
}

async function onResumeTicket(ticketId: string) {
  await updateStatus(ticketId, 'InProgress')
  await fetchTickets()
}
</script>

<template>
  <div class="space-y-6 pb-16">
    <p v-if="loadError" class="text-sm text-destructive" role="alert" data-testid="tickets-load-error">
      {{ loadError }}
    </p>
    <!-- Header -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-2 border-b border-border">
      <div
        role="button"
        tabindex="0"
        @click="resetPageFilters"
        @keydown.enter="resetPageFilters"
        class="flex items-center gap-3 cursor-pointer select-none group p-1 -m-1 rounded-lg transition-colors hover:bg-muted/50"
        :title="t('tickets.list.headerTitle')"
      >
        <Wrench class="size-6 shrink-0 text-muted-foreground" />
        <div>
          <div class="flex items-center gap-2.5">
            <h1 class="text-2xl font-bold tracking-tight text-foreground group-hover:text-foreground/90 transition-colors">
              {{ t('nav.items.tickets') }}
            </h1>
            <Badge
              v-if="pendingOfflineCount > 0"
              variant="outline"
              class="border-amber-500/40 text-amber-700 dark:text-amber-400 bg-amber-500/10 text-xs font-medium flex items-center gap-1.5 px-2 py-0.5 rounded-md"
            >
              <WifiOff class="size-3" />
              <span>{{ t('tickets.list.offlineQueued', { count: pendingOfflineCount }) }}</span>
            </Badge>
          </div>
          <p class="text-sm text-muted-foreground mt-0.5 group-hover:text-foreground transition-colors">
            {{ t('tickets.list.subtitle') }}
          </p>
        </div>
      </div>

      <!-- Action Toolbar -->
      <div class="flex flex-wrap items-center gap-2">
        <!-- 3-Way View Switch + Split Mode Toggle -->
        <div class="bg-muted p-0.5 rounded-lg border border-border flex items-center gap-0.5">
          <Button
            variant="ghost"
            :aria-pressed="activeViewMode === 'list'"
            @click="activeViewMode = 'list'"
            :class="activeViewMode === 'list' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
            class="px-2.5 py-1 rounded-md text-xs font-medium h-7 transition-colors cursor-pointer"
          >
            <LayoutList class="w-3.5 h-3.5 mr-1" />
            {{ t('tickets.list.view.list') }}
          </Button>

          <Button
            variant="ghost"
            :aria-pressed="activeViewMode === 'kanban'"
            @click="activeViewMode = 'kanban'"
            :class="activeViewMode === 'kanban' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
            class="px-2.5 py-1 rounded-md text-xs font-medium h-7 transition-colors cursor-pointer"
          >
            <Columns class="w-3.5 h-3.5 mr-1" />
            {{ t('tickets.list.view.kanban') }}
          </Button>

          <Button
            variant="ghost"
            :aria-pressed="activeViewMode === 'resolved'"
            @click="activeViewMode = 'resolved'"
            :class="activeViewMode === 'resolved' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
            class="px-2.5 py-1 rounded-md text-xs font-medium h-7 transition-colors cursor-pointer"
          >
            <History class="w-3.5 h-3.5 mr-1" />
            {{ t('tickets.list.view.resolved') }}
          </Button>

        </div>

        <!-- Split: the list opens tickets in a side panel (the kanban board always does) -->
        <Button
          v-if="activeViewMode === 'list'"
          variant="outline"
          size="sm"
          :aria-pressed="splitView"
          data-testid="tickets-split-toggle"
          @click="splitView = !splitView"
          :class="splitView ? 'bg-indigo-600 text-white font-bold border-indigo-600 hover:bg-indigo-500 hover:text-white' : 'border-border bg-card text-muted-foreground hover:text-foreground'"
          class="px-2.5 rounded-lg text-xs font-medium h-8 transition-colors cursor-pointer"
          :title="t('tickets.list.splitTitle')"
        >
          <Columns2 class="w-3.5 h-3.5 mr-1" />
          {{ t('tickets.list.split') }}
        </Button>

        <!-- Compact Settings & Tools Menu -->
        <DropdownMenu>
          <DropdownMenuTrigger as-child>
            <Button
              variant="outline"
              size="sm"
              class="border-border bg-card hover:bg-muted text-foreground rounded-lg px-3 h-8 text-xs font-medium flex items-center gap-1.5 transition-colors cursor-pointer"
              :title="t('tickets.list.settingsTitle')"
            >
              <SlidersHorizontal class="h-3.5 w-3.5 text-indigo-600 dark:text-indigo-400" />
              <span>{{ t('tickets.list.settings') }}</span>
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" class="w-64">
            <DropdownMenuLabel class="text-2xs font-semibold text-muted-foreground uppercase tracking-wide px-2 py-1">
              {{ t('tickets.list.displayStyle') }}
            </DropdownMenuLabel>
            <DropdownMenuSub>
              <DropdownMenuSubTrigger class="text-xs flex items-center gap-2 cursor-pointer">
                <Palette class="size-3.5 text-indigo-500" />
                <span>{{ t('tickets.list.fillMode') }}</span>
                <Badge variant="outline" class="ml-auto text-xs py-0 px-1 capitalize">
                  {{ t(`tickets.list.fill.${fillMode}`) }}
                </Badge>
              </DropdownMenuSubTrigger>
              <DropdownMenuSubContent class="w-48">
                <DropdownMenuRadioGroup v-model="fillMode">
                  <DropdownMenuRadioItem value="outline" class="text-xs cursor-pointer">
                    <span>{{ t('tickets.list.fill.outline') }}</span>
                  </DropdownMenuRadioItem>
                  <DropdownMenuRadioItem value="semi-filled" class="text-xs cursor-pointer">
                    <span>{{ t('tickets.list.fill.semi-filled') }}</span>
                  </DropdownMenuRadioItem>
                  <DropdownMenuRadioItem value="filled" class="text-xs cursor-pointer">
                    <span>{{ t('tickets.list.fill.filled') }}</span>
                  </DropdownMenuRadioItem>
                </DropdownMenuRadioGroup>
              </DropdownMenuSubContent>
            </DropdownMenuSub>

            <DropdownMenuSeparator />

            <DropdownMenuLabel class="text-2xs font-semibold text-muted-foreground uppercase tracking-wide px-2 py-1">
              {{ t('tickets.list.shopfloorDisplays') }}
            </DropdownMenuLabel>
            <DropdownMenuItem as-child>
              <NuxtLink to="/dashboard/tickets/monitor" class="text-xs flex items-center gap-2 cursor-pointer w-full">
                <Tv class="size-3.5 text-indigo-500" />
                <span>{{ t('tickets.list.tvMonitor') }}</span>
              </NuxtLink>
            </DropdownMenuItem>
            <DropdownMenuItem @select="showQrGeneratorModal = true" class="text-xs flex items-center gap-2 cursor-pointer">
              <QrCode class="size-3.5 text-indigo-500" />
              <span>{{ t('tickets.list.generateQr') }}</span>
            </DropdownMenuItem>

            <DropdownMenuSeparator />

            <DropdownMenuLabel class="text-2xs font-semibold text-muted-foreground uppercase tracking-wide px-2 py-1">
              {{ t('tickets.list.templatesGovernance') }}
            </DropdownMenuLabel>
            <DropdownMenuItem as-child>
              <NuxtLink to="/dashboard/tickets/templates" class="text-xs flex items-center gap-2 cursor-pointer w-full">
                <FileText class="size-3.5 text-indigo-500" />
                <span>{{ t('tickets.list.templatesCatalog') }}</span>
              </NuxtLink>
            </DropdownMenuItem>
            <DropdownMenuItem as-child>
              <NuxtLink to="/dashboard/machine-groups" class="text-xs flex items-center gap-2 cursor-pointer w-full">
                <FolderTree class="size-3.5 text-indigo-500" />
                <span>{{ t('tickets.list.machineGroups') }}</span>
              </NuxtLink>
            </DropdownMenuItem>
            <DropdownMenuItem as-child>
              <NuxtLink to="/dashboard/delegations" class="text-xs flex items-center gap-2 cursor-pointer w-full">
                <Users class="size-3.5 text-cyan-500" />
                <span>{{ t('tickets.list.delegations') }}</span>
              </NuxtLink>
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>

        <!-- Scan QR Button (Inline Toggle) -->
        <Button
          variant="outline"
          size="sm"
          @click="showQrScanner = !showQrScanner"
          class="border-border bg-card hover:bg-muted text-foreground rounded-lg px-3 h-8 text-xs font-medium flex items-center gap-1.5 transition-colors cursor-pointer"
        >
          <Camera class="h-3.5 w-3.5 text-indigo-600 dark:text-indigo-400" />
          <span>{{ showQrScanner ? t('tickets.list.closeScanner') : t('tickets.list.scanQr') }}</span>
        </Button>

        <!-- Primary Action: Dedicated New Incident Page -->
        <NuxtLink :to="reportIncidentLocation" data-testid="tickets-report-incident">
          <Button
            size="sm"
            class="bg-primary hover:bg-primary/90 text-primary-foreground rounded-lg px-3.5 h-8 text-xs font-semibold flex items-center gap-1.5 transition-colors cursor-pointer"
          >
            <Plus class="h-3.5 w-3.5" />
            <span>{{ t('tickets.list.reportIncident') }}</span>
          </Button>
        </NuxtLink>
      </div>
    </div>

    <!-- Dynamic In-Page QR Scanner (Zero Blocking Backdrop) -->
    <div
      v-if="showQrScanner"
      class="p-4 bg-card border border-border rounded-lg relative animate-in fade-in duration-200"
    >
      <div class="flex items-center justify-between pb-3 mb-3 border-b border-border">
        <div class="flex items-center gap-2">
          <Camera class="size-4 text-indigo-500" />
          <span class="text-xs font-bold text-foreground">{{ t('tickets.list.scannerTitle') }}</span>
        </div>
        <Button variant="ghost" size="sm" @click="showQrScanner = false" class="size-7 p-0 rounded-lg" :aria-label="t('tickets.list.closeScanner')">
          <X class="size-4" />
        </Button>
      </div>
      <QrScanner @scanned="onQrScanned" @close="showQrScanner = false" />
    </div>

    <!-- Personal Dedicated Header (Hides completely if empty) -->
    <TicketPersonalHeader
      :tickets="tickets"
      @select-ticket="onSelectTicket"
      @pickup-ticket="onPickupTicket"
      @resume-ticket="onResumeTicket"
    />

    <!-- Persistent Line-Stop Alarm Banner -->
    <LineStopAlarmBanner
      :tickets="tickets"
      @select-ticket="onSelectTicket"
    />

    <!-- Summary: one line by default (the list comes first); the tiles and analytics on request -->
    <div
      class="flex flex-wrap items-center gap-x-4 gap-y-1 px-3.5 py-2 bg-card border border-border rounded-lg text-xs"
      data-testid="tickets-summary"
    >
      <template v-if="!ticketsFirstLoad && metrics">
        <span><strong class="text-foreground">{{ summaryOpenCount }}</strong> <span class="text-muted-foreground">{{ t('tickets.list.summary.open') }}</span></span>
        <span><strong class="text-rose-600 dark:text-rose-400">{{ metrics.criticalCount || 0 }}</strong> <span class="text-muted-foreground">{{ t('tickets.list.summary.critical') }}</span></span>
        <span><strong class="text-amber-600 dark:text-amber-400">{{ metrics.pendingCount || 0 }}</strong> <span class="text-muted-foreground">{{ t('tickets.list.summary.pending') }}</span></span>
        <span><strong class="text-rose-600 dark:text-rose-400">{{ metrics.escalatedCount || 0 }}</strong> <span class="text-muted-foreground">{{ t('tickets.list.summary.escalated') }}</span></span>
        <span><span class="text-muted-foreground">SLA</span> <strong class="text-foreground">{{ metrics.slaCompliancePercent != null ? `${metrics.slaCompliancePercent}%` : '—' }}</strong></span>
      </template>
      <span v-else class="text-muted-foreground">{{ t('tickets.list.summary.title') }}</span>
      <button
        type="button"
        class="ml-auto inline-flex items-center gap-1 font-medium text-indigo-600 dark:text-indigo-300 hover:text-foreground px-2 py-0.5 rounded hover:bg-muted cursor-pointer"
        :aria-expanded="showSummary"
        aria-controls="tickets-summary-detail"
        data-testid="tickets-summary-toggle"
        @click="toggleSummary"
      >
        <span>{{ showSummary ? t('tickets.list.summary.hide') : t('tickets.list.summary.show') }}</span>
        <ChevronUp v-if="showSummary" class="size-3.5" aria-hidden="true" />
        <ChevronDown v-else class="size-3.5" aria-hidden="true" />
      </button>
    </div>

    <!-- Metrics Cards Overview -->
    <div v-if="showSummary" id="tickets-summary-detail">
      <SkeletonStatTiles v-if="ticketsFirstLoad" :count="6" grid-class="grid-cols-2 md:grid-cols-3 lg:grid-cols-6 gap-3" />
      <TicketMetricsOverview
        v-else
        :metrics="metrics || undefined"
        :active-filter="activeMetricFilter"
        @filter-change="onMetricFilterChange"
      />
    </div>

    <!-- Active Metric Filter Chip Bar -->
    <div
      v-if="activeMetricFilter"
      class="flex items-center justify-between px-3.5 py-2 bg-indigo-500/10 border border-indigo-500/20 rounded-lg text-xs text-indigo-700 dark:text-indigo-300 animate-in fade-in duration-200"
    >
      <div class="flex items-center gap-2">
        <Filter class="size-3.5 text-indigo-600 dark:text-indigo-400" />
        <span>{{ t('tickets.list.filteringBy') }} <strong class="text-foreground capitalize">{{ activeMetricFilterLabel }}</strong></span>
        <span class="text-muted-foreground">{{ t('tickets.list.matched', { count: displayedTickets.length }) }}</span>
      </div>
      <button
        @click="clearMetricFilter"
        class="text-xs text-indigo-600 dark:text-indigo-300 hover:text-foreground flex items-center gap-1 font-medium px-2 py-0.5 rounded hover:bg-indigo-500/20 transition-colors cursor-pointer"
      >
        <X class="size-3.5" />
        <span>{{ t('tickets.list.clearFilter') }}</span>
      </button>
    </div>

    <!-- URL Filter Chips: what a deep link (search, context menu, station view) narrowed the list to -->
    <div
      v-if="urlFilterChips.length > 0"
      data-testid="ticket-url-filters"
      class="flex flex-wrap items-center gap-2 px-3.5 py-2 bg-indigo-500/10 border border-indigo-500/20 rounded-lg text-xs text-indigo-700 dark:text-indigo-300"
    >
      <Filter class="size-3.5 text-indigo-600 dark:text-indigo-400" />
      <span
        v-for="chip in urlFilterChips"
        :key="chip.key"
        class="inline-flex items-center gap-1.5 pl-2 pr-1 py-0.5 rounded-md bg-background/70 border border-indigo-500/20"
      >
        <span class="text-muted-foreground">{{ chip.label }}:</span>
        <strong class="text-foreground max-w-[260px] truncate">{{ chip.value }}</strong>
        <button
          type="button"
          class="p-0.5 rounded hover:bg-indigo-500/20 cursor-pointer"
          :aria-label="t('tickets.list.chip.remove', { label: chip.label })"
          @click="clearUrlFilter(chip.params)"
        >
          <X class="size-3" />
        </button>
      </span>
      <span class="text-muted-foreground">{{ t('tickets.list.matched', { count: displayedTickets.length }) }}</span>
    </div>

    <!-- Tag Cloud Filter Bar -->
    <div v-if="availableTags.length > 0" class="px-3 py-2 bg-card border border-border rounded-lg">
      <TagFilterBar
        :available-tags="availableTags"
        :selected-tags="selectedTags"
        @update:selected-tags="selectedTags = $event"
      />
    </div>

    <!-- Master-Detail Dual-Pane Workstation Container -->
    <div class="grid grid-cols-12 gap-5 items-start">
      <!-- Master View: List, Kanban, or Resolved Log -->
      <div
        class="transition-colors duration-200"
        :class="selectedTicket && panelMode ? 'col-span-12 lg:col-span-7 xl:col-span-8' : 'col-span-12'"
      >
        <SkeletonTable v-if="ticketsFirstLoad" :columns="6" :toolbar="false" />
        <template v-else-if="activeViewMode === 'list'">
          <TicketList
            v-model:search="searchText"
            :tickets="displayedTickets"
            :paged="serverPaging"
            :loading="isLoading"
            :fill-mode="fillMode"
            @selectTicket="onSelectTicket"
            @reserveTicket="onReserveTicket"
          />
        </template>

        <template v-else-if="activeViewMode === 'kanban'">
          <TicketKanbanBoard
            v-model:search="searchText"
            :tickets="displayedTickets"
            :paged="serverPaging"
            :fill-mode="fillMode"
            @selectTicket="onSelectTicket"
            @moveStatus="onMoveStatus"
            @setPending="onSetPending"
            @escalateTicket="onEscalateTicket"
            @resolveEscalation="onResolveEscalation"
            @closeRefused="onCloseRefused"
          />
        </template>

        <template v-else-if="activeViewMode === 'resolved'">
          <TicketResolvedLog
            :tickets="displayedTickets"
          />
        </template>
      </div>

      <!-- Detail Inspector Pane: Split Workbench Inspector (Zero Pop-ups, Zero Overlays) -->
      <div
        v-if="selectedTicket && panelMode"
        class="col-span-12 lg:col-span-5 xl:col-span-4 sticky top-4"
      >
        <TicketDetailWorkbench
          ref="workbenchRef"
          :ticket="selectedTicket"
          @close="closePanel"
          @updated="fetchTickets"
        />
      </div>
    </div>

    <TicketResolveDialog
      :open="resolvingTicket !== null"
      :ticket="resolvingTicket"
      @update:open="open => { if (!open) resolvingTicket = null }"
      @resolved="onResolved"
    />

    <!-- Actionable Machine QR Code Generator Modal: the user picks the station in the drawer. -->
    <MachineQrModal
      :open="showQrGeneratorModal"
      @close="showQrGeneratorModal = false"
    />
  </div>
</template>
