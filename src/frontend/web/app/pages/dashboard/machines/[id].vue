<script setup lang="ts">
/**
 * One station (machine) on its own page: /dashboard/machines/<id | custom identifier | name | handle>.
 *
 * Tabs (`?tab=`): overview (live telemetry, open tickets, controllers), tickets, hardware, twin
 * (3D model and schematic), coverage (dedications, ticket routing, escalation ladder), lifecycle
 * (status, decommission, service journal). The facts rail (identity, hierarchy, ownership) stays
 * beside every tab.
 *
 * Data: the machine directory (`/api/machines`, resolves any identifier), the station tree, the
 * caller's tickets filtered to this station, the service journal, the coverage resolution and the
 * escalation preview. Live: this station's telemetry only (`useStationLive`), ticket events.
 */
import { apiV1 } from '~/utils/apiV1'
import { enumLabel } from '~/utils/enumLabels'
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { Factory, MapPin, Plus, RefreshCw, Wrench, Activity, Play, PowerOff } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { ChipGroup } from '~/components/ui/chip'
import { SegmentedControl } from '~/components/ui/segmented-control'
import PageHeader from '~/components/common/PageHeader.vue'
import PageTabs, { type PageTab } from '~/components/common/PageTabs.vue'
import PageSection from '~/components/common/PageSection.vue'
import MentionedInTasksPanel from '~/components/tasks/MentionedInTasksPanel.vue'
import PageState from '~/components/common/PageState.vue'
import DetailLayout from '~/components/common/DetailLayout.vue'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import EntityLink from '~/components/common/EntityLink.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import Timeline, { type TimelineEntry } from '~/components/common/Timeline.vue'
import RbacTooltip from '~/components/common/RbacTooltip.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import DynamicUiExtensions from '~/components/lua/DynamicUiExtensions.vue'
import StationLivePanel from '~/components/machines/station/StationLivePanel.vue'
import StationControllersPanel from '~/components/machines/station/StationControllersPanel.vue'
import StationHardwareTree from '~/components/machines/station/StationHardwareTree.vue'
import StationTwinPanel from '~/components/machines/station/StationTwinPanel.vue'
import StationLifecyclePanel from '~/components/machines/station/StationLifecyclePanel.vue'
import StationDedicationsPanel from '~/components/machines/station/StationDedicationsPanel.vue'
import StationPhysicalView from '~/components/inventory/StationPhysicalView.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { useTabQuery } from '~/composables/useTabQuery'
import { useStationTopology, stationParts } from '~/composables/useStationTopology'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { useOrganizationNames } from '~/composables/useOrganizationNames'
import { useAuthSession } from '~/composables/useAuthSession'
import { rowChangeRefusal, sharedRowReadOnlyReason } from '~/utils/tenantRows'
import { hasPlantWideAccess } from '~/utils/roles'
import { findMachineByRef, stationAliases, ticketMatchesStation } from '~/utils/deepLinkQueries'
import { controllerPath, machinePath, type MachinePageTab } from '~/utils/entityLinks'
import { ticketIsOpen, stationStatus, stationStatusActions, ticketPriorityTone, ticketStatus, type StationStatusAction } from '~/utils/stationStatus'
import { formatDate, formatDateTime, relativeTimeLabel } from '~/utils/dateFormat'
import { slaState } from '~/utils/dashboardFormat'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import type { TableSort } from '~/utils/dataTable'
import type { MaintenanceTicket, MaintenanceEvent } from '~/types/maintenance'
import type { TicketEscalationState } from '~/utils/escalationMatrix'

definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const stationRef = computed(() => {
  const raw = route.params?.id
  return String(Array.isArray(raw) ? raw[0] : raw ?? '')
})

const { canManageEndpoints } = useRbacPermission()
const { userRole } = useAuthSession()
// Organisation names instead of ids; a machine without one is visible to every organisation.
const { organizationLabel } = useOrganizationNames()

// ── The station record ──────────────────────────────────────────────────────
const machines = ref<any[]>([])
const loaded = ref(false)
const loadError = ref<{ kind: 'forbidden' | 'error'; message: string } | null>(null)
const refreshing = ref(false)
/** Fields only the single-machine endpoint carries (criticality, technologies, barcode). */
const extra = ref<Record<string, any> | null>(null)

const machine = computed<any | null>(() => findMachineByRef(machines.value, stationRef.value))
const { showSkeleton, track } = useInitialLoad(() => !!machine.value)

async function loadMachines() {
  try {
    // Decommissioned stations keep their page, so ask for them explicitly.
    const list = await $fetch<any[]>('/api/machines', { query: { includeDecommissioned: true } })
    machines.value = Array.isArray(list) ? list : []
    loadError.value = null
  } catch (caught) {
    const err = asFetchError(caught)
    const status = err?.statusCode ?? (caught as any)?.response?.status
    loadError.value = status === 401 || status === 403
      ? { kind: 'forbidden', message: '' }
      : { kind: 'error', message: fetchErrorMessage(err, '') }
  } finally {
    loaded.value = true
  }
}

async function loadExtra(id: string) {
  try {
    const record = await apiV1<Record<string, any>>(`Machine/${encodeURIComponent(id)}`)
    if (machine.value?.id === id) extra.value = record
  } catch {
    // The directory record is enough; these facts stay empty.
  }
}

const stationId = computed(() => String(machine.value?.id || ''))
const title = computed(() => machine.value?.displayName || machine.value?.name || machine.value?.customIdentifier || 'Station')
const shortName = computed(() => machine.value?.name || machine.value?.customIdentifier || title.value)
const status = computed(() => stationStatus(machine.value?.status))
// A station without an organisation is read-only for organisation users: the backend answers 403 to its writes.
const SHARED_STATION_READ_ONLY = sharedRowReadOnlyReason('station')
const sharedReadOnly = computed(() => !!machine.value && rowChangeRefusal(machine.value, hasPlantWideAccess(userRole.value), 'station') !== null)
const isRetired = computed(() => ['decommissioned', 'dismantled'].includes(String(machine.value?.status || '').toLowerCase()))

usePageBreadcrumb(() => (machine.value ? shortName.value : ''), { title: () => (machine.value ? `${shortName.value} · Machines` : 'Machines') })

// ── Tabs ────────────────────────────────────────────────────────────────────
const TAB_VALUES: readonly MachinePageTab[] = ['overview', 'tickets', 'hardware', 'twin', 'coverage', 'lifecycle']
const tab = useTabQuery<MachinePageTab>(TAB_VALUES, 'overview')

// ── Topology (controllers, parts, model) ────────────────────────────────────
const { tree, loading: treeLoading, applyModelUrl } = useStationTopology(stationId, machine)
const partCount = computed(() => stationParts(tree.value).length)
const controllerCount = computed(() => (tree.value?.controllers?.length ?? machine.value?.controllers?.length ?? 0))

// ── Tickets of this station ─────────────────────────────────────────────────
const allTickets = ref<MaintenanceTicket[]>([])
const ticketsLoaded = ref(false)
const ticketsError = ref('')

async function loadTickets() {
  try {
    const res = await $fetch<{ tickets: MaintenanceTicket[] }>('/api/tickets')
    allTickets.value = Array.isArray(res?.tickets) ? res.tickets : []
    ticketsError.value = ''
  } catch (caught) {
    ticketsError.value = asFetchError(caught)?.message || 'Tickets could not be loaded.'
  } finally {
    ticketsLoaded.value = true
  }
}

const tickets = computed(() => {
  if (!machine.value) return []
  const aliases = stationAliases([machine.value.id], [machine.value])
  return allTickets.value.filter(t => ticketMatchesStation(t, aliases))
})
const openTickets = computed(() => tickets.value.filter(t => ticketIsOpen(t.status)))

const PRIORITY_RANK: Record<string, number> = { Critical: 0, High: 1, Medium: 2, Low: 3 }
const ticketFilter = ref<'open' | 'closed' | 'all'>('open')
const ticketSort = ref<TableSort | null>({ key: 'createdAt', dir: 'desc' })
const shownTickets = computed(() => ticketFilter.value === 'all' ? tickets.value
  : ticketFilter.value === 'open' ? openTickets.value : tickets.value.filter(t => !ticketIsOpen(t.status)))
const ticketFilterOptions = computed(() => [
  { value: 'open', label: 'Open', count: openTickets.value.length },
  { value: 'closed', label: 'Resolved / closed', count: tickets.value.length - openTickets.value.length },
  { value: 'all', label: 'All', count: tickets.value.length }
])

const now = ref(Date.now())
let clock: ReturnType<typeof setInterval> | null = null

const slaOf = (t: MaintenanceTicket) => {
  const due = (t as any).slaDueAt
  if (!due || !ticketIsOpen(t.status)) return { label: '—', tone: 'none' as const }
  return slaState(new Date(due).getTime() - now.value)
}

const ticketColumns: DataTableColumn<MaintenanceTicket>[] = [
  { key: 'ticketNumber', label: 'Ticket', sortable: true, class: 'whitespace-nowrap' },
  { key: 'title', label: 'Title', sortable: true, primary: true, class: 'min-w-48' },
  { key: 'status', label: 'Status', sortable: true },
  { key: 'priority', label: 'Priority', sortable: true, sortValue: t => PRIORITY_RANK[t.priority] ?? 9 },
  { key: 'assignee', label: 'Assignee', sortable: true, sortValue: t => (t as any).assignedTechnicianName, hideBelow: 'lg' },
  { key: 'createdAt', label: 'Opened', sortable: true, sortValue: t => Date.parse((t as any).createdAt) || null, class: 'whitespace-nowrap' },
  { key: 'sla', label: 'SLA', sortable: true, sortValue: t => Date.parse((t as any).slaDueAt) || null, class: 'whitespace-nowrap', hideBelow: 'md' }
]
const overviewTicketColumns = ticketColumns.filter(c => c.key !== 'assignee')
const ticketTo = (t: MaintenanceTicket) => `/dashboard/tickets/${encodeURIComponent(t.id)}`
const newTicketTo = computed(() => ({ path: '/dashboard/tickets/new', query: { stationId: stationId.value } }))

// ── Service journal ─────────────────────────────────────────────────────────
interface ServiceLog { id: string; timestamp: string; author?: string; entryType?: string; summary?: string; details?: string; linkedTicketId?: string | null }
const serviceLogs = ref<ServiceLog[]>([])
const serviceLogsLoaded = ref(false)
const serviceLogsFor = ref('')

async function loadServiceLogs() {
  const id = stationId.value
  if (!id) return
  serviceLogsFor.value = id
  try {
    const rows = await apiV1<ServiceLog[]>(`Machine/${encodeURIComponent(id)}/service-logs`, { query: { limit: 100 } })
    if (serviceLogsFor.value === id) serviceLogs.value = Array.isArray(rows) ? rows : []
  } catch {
    if (serviceLogsFor.value === id) serviceLogs.value = []
  } finally {
    serviceLogsLoaded.value = true
  }
}

const words = (value: unknown) => enumLabel(value, '')
const history = computed<TimelineEntry[]>(() => serviceLogs.value.map(log => ({
  id: log.id,
  at: log.timestamp,
  title: log.summary || words(log.entryType) || 'Entry',
  detail: log.details,
  actor: log.author,
  kind: words(log.entryType),
  tone: log.entryType === 'EmergencyRepair' ? 'bad' : log.entryType === 'Decommission' ? 'warn' : 'neutral',
  to: log.linkedTicketId ? `/dashboard/tickets/${log.linkedTicketId}` : null
})))

// ── Coverage: who gets this station's tickets, and the escalation ladder ────
interface Resolution {
  recipeName?: string | null
  technology?: string | null
  effectiveAssigneeId?: string | null
  effectiveAssigneeName?: string | null
  effectiveGroupId?: string | null
  effectiveGroupName?: string | null
  isOnCallFallback?: boolean
  resolutionReason?: string | null
}
const resolution = ref<Resolution | null>(null)
const coverageLoadedFor = ref('')
const escalationPriority = ref<'Critical' | 'High' | 'Medium' | 'Low'>('High')
const escalation = ref<TicketEscalationState | null>(null)
const escalationError = ref('')

async function loadCoverage() {
  const id = stationId.value
  if (!id || coverageLoadedFor.value === id) return
  coverageLoadedFor.value = id
  try {
    const resolved = await apiV1<Resolution | null>(`Delegation/resolve/${encodeURIComponent(id)}`, { query: { discipline: 99, scheduleType: 1 } })
    if (coverageLoadedFor.value === id) resolution.value = resolved ?? null
  } catch {
    if (coverageLoadedFor.value === id) resolution.value = null
  }
}

async function loadEscalation() {
  const id = stationId.value
  if (!id) return
  try {
    escalation.value = await apiV1<TicketEscalationState>('/api/v1/escalations/matrix/preview', {
      method: 'POST',
      body: { priority: escalationPriority.value, isLineStop: false, elapsedMinutes: 0, stationId: id }
    })
    escalationError.value = ''
  } catch (caught) {
    escalation.value = null
    const err = asFetchError(caught)
    escalationError.value = err?.statusCode === 403 ? 'Your role cannot read the escalation matrix.' : 'The escalation ladder could not be loaded.'
  }
}

const ladder = computed(() => (escalation.value?.ladder ?? []).filter(step => step.enabled))
const minutes = (m: number) => (m >= 60 ? `${Math.floor(m / 60)} h${m % 60 ? ` ${m % 60} min` : ''}` : `${m} min`)

// ── Status change (maintenance, inactive, back into use) ────────────────────────────────────
const statusBusy = ref(false)
const statusError = ref('')
// The changes the viewer's role may make are enabled; the others stay visible, disabled with who may (backend rule
// in `stationStatusActions`). Retiring is the lifecycle tab's decommission form.
const statusActions = computed(() => (machine.value ? stationStatusActions(machine.value.status, userRole.value) : []))
function statusActionTestId(action: StationStatusAction): string {
  if (action.label === 'Return to service') return 'machine-return-to-service'
  if (action.status === 'inactive') return 'machine-set-inactive'
  if (action.label === 'Reactivate') return 'machine-reactivate'
  return 'machine-toggle-maintenance'
}
async function setStatus(next: StationStatusAction['status']) {
  if (!stationId.value) return
  statusBusy.value = true
  statusError.value = ''
  try {
    await apiV1(`machine/${encodeURIComponent(stationId.value)}/status`, { method: 'PUT', body: { status: next } })
    await refresh()
  } catch (caught) {
    statusError.value = fetchErrorMessage(caught, 'The status could not be changed.')
  } finally {
    statusBusy.value = false
  }
}

// ── Facts rail ──────────────────────────────────────────────────────────────
const groupLink = (id?: string | null) => (id ? `/dashboard/machine-groups/${encodeURIComponent(id)}` : null)

const identity = computed<PropertyItem[]>(() => {
  const m = machine.value || {}
  const x = extra.value || {}
  return [
    { key: 'identifier', label: 'Identifier', value: m.customIdentifier, mono: true },
    { key: 'name', label: 'Name', value: m.name, hidden: !m.name || m.name === title.value },
    { key: 'type', label: 'Type', value: words(m.machineType) },
    { key: 'cell', label: 'Cell type', value: m.cellType, hidden: !m.cellType },
    { key: 'criticality', label: 'Criticality', value: x.criticality ? String(x.criticality).replace(/_/g, ' ') : '', hidden: !x.criticality },
    { key: 'technologies', label: 'Technologies', value: Array.isArray(x.technologies) ? x.technologies.join(', ') : '', hidden: !x.technologies?.length },
    { key: 'barcode', label: 'Barcode', value: x.barcode, mono: true, hidden: !x.barcode },
    { key: 'handle', label: 'Floor-plan pin', value: m.pinnedObjectHandle, mono: true },
    { key: 'organisation', label: 'Organisation', value: organizationLabel(m.organizationId) },
    { key: 'id', label: 'Record id', value: m.id, mono: true }
  ]
})

const hierarchy = computed<PropertyItem[]>(() => {
  const m = machine.value || {}
  return [
    { key: 'bu', label: 'Business unit', value: m.businessUnitGroupName, to: groupLink(m.businessUnitGroupId) },
    { key: 'project', label: 'Project', value: m.projectGroupName, to: groupLink(m.projectGroupId) },
    { key: 'line', label: 'Line', value: m.lineGroupName || m.groupId, to: groupLink(m.lineGroupId) },
    { key: 'subline', label: 'Sub-line', value: m.subLineGroupName, to: groupLink(m.subLineGroupId), hidden: !m.subLineGroupName },
    { key: 'parent', label: 'Part of', value: m.parentMachineName, to: m.parentMachineId ? machinePath(m.parentMachineId) : null, hidden: !m.parentMachineId }
  ]
})

const ownership = computed<PropertyItem[]>(() => {
  const m = machine.value || {}
  return [
    { key: 'owner', label: 'Owner', value: m.owner, to: m.ownerUserId ? `/dashboard/users/${encodeURIComponent(m.ownerUserId)}` : null },
    { key: 'spoc', label: 'Contact (SPOC)', value: m.spoc, to: m.spocUserId ? `/dashboard/users/${encodeURIComponent(m.spocUserId)}` : null },
    {
      key: 'technician', label: 'Preferred technician', value: m.preferredTechnicianName,
      to: m.preferredTechnicianId ? `/dashboard/users/${encodeURIComponent(m.preferredTechnicianId)}` : null
    }
  ]
})

const tabs = computed<PageTab<MachinePageTab>[]>(() => [
  { value: 'overview', label: 'Overview' },
  { value: 'tickets', label: 'Tickets', count: ticketsLoaded.value ? openTickets.value.length : null },
  { value: 'hardware', label: 'Hardware', count: tree.value ? partCount.value + controllerCount.value : null },
  { value: 'twin', label: '3D & schematic' },
  { value: 'coverage', label: 'Coverage' },
  { value: 'lifecycle', label: 'Lifecycle & history' }
])

// ── Loading and live updates ────────────────────────────────────────────────
async function refresh() {
  refreshing.value = true
  try {
    await Promise.all([loadMachines(), loadTickets()])
    if (stationId.value) await Promise.all([loadServiceLogs(), loadExtra(stationId.value)])
  } finally {
    refreshing.value = false
  }
}

watch(stationId, (id, previous) => {
  if (!id || id === previous) return
  extra.value = null
  resolution.value = null
  escalation.value = null
  coverageLoadedFor.value = ''
  serviceLogsLoaded.value = false
  void loadExtra(id)
  void loadServiceLogs()
  if (tab.value === 'coverage') { void loadCoverage(); void loadEscalation() }
})

// The coverage tab's requests are made when it is first shown.
watch([tab, stationId], ([current, id]) => {
  if (current === 'coverage' && id) { void loadCoverage(); if (!escalation.value) void loadEscalation() }
}, { immediate: true })
watch(escalationPriority, () => { void loadEscalation() })

let unsubscribe: (() => void) | null = null
let reloadTimer: ReturnType<typeof setTimeout> | null = null
/** Ticket events of any station arrive here; a reload is cheap and debounced. */
function onLiveEvent(ev: MaintenanceEvent) {
  if (!/^(Ticket|StatusChanged)/.test(String(ev.type))) return
  if (reloadTimer) return
  reloadTimer = setTimeout(() => {
    reloadTimer = null
    void loadTickets()
    void loadServiceLogs()
  }, 1500)
}

onMounted(async () => {
  clock = setInterval(() => { now.value = Date.now() }, 30_000)
  void loadTickets()
  await track(loadMachines())
  try {
    const { getMaintenanceService } = await import('~/services/maintenance')
    unsubscribe = getMaintenanceService()?.subscribeToEvents?.(onLiveEvent) ?? null
  } catch {
    // No hub: the page shows what it loaded; Refresh re-reads it.
  }
})

onUnmounted(() => {
  if (clock) clearInterval(clock)
  if (reloadTimer) clearTimeout(reloadTimer)
  if (unsubscribe) { try { unsubscribe() } catch { /* already gone */ } }
})
</script>

<template>
  <div class="pb-12" data-testid="machine-page">
    <SkeletonPage v-if="showSkeleton" variant="detail" label="Loading the station…" />

    <PageState
      v-else-if="loadError && !machine"
      :kind="loadError.kind"
      entity="station"
      :message="loadError.message"
      back-to="/dashboard/machines"
      back-label="All machines"
      @retry="refresh"
    />

    <PageState
      v-else-if="!machine"
      kind="not-found"
      entity="station"
      :reference="stationRef"
      back-to="/dashboard/machines"
      back-label="All machines"
    />

    <div v-else class="space-y-6">
      <PageHeader :title="title" :icon="Factory" back-to="/dashboard/machines" back-label="Machines" test-id="machine-title">
        <template #status>
          <StatusBadge :tone="status.tone" :label="status.label" data-testid="machine-status" />
          <StatusBadge v-if="openTickets.length" tone="bad" :label="`${openTickets.length} open ticket${openTickets.length === 1 ? '' : 's'}`" />
        </template>
        <template #meta>
          <span v-if="machine.customIdentifier" class="font-mono text-[13px]">{{ machine.customIdentifier }}</span>
          <span v-if="machine.machineType">{{ words(machine.machineType) }}</span>
          <NuxtLink v-if="machine.lineGroupId" :to="groupLink(machine.lineGroupId)!" class="hover:underline">{{ machine.lineGroupName || machine.groupId }}</NuxtLink>
          <span v-else-if="machine.groupId">{{ machine.groupId }}</span>
        </template>
        <template #actions>
          <Button as-child size="sm" class="h-8 gap-1.5">
            <NuxtLink :to="newTicketTo" data-testid="machine-new-ticket"><Plus class="size-3.5" />New ticket</NuxtLink>
          </Button>
          <Button v-if="machine.pinnedObjectHandle" as-child size="sm" variant="outline" class="h-8 gap-1.5">
            <NuxtLink :to="{ path: '/dashboard/map', query: { stationId: machine.pinnedObjectHandle } }"><MapPin class="size-3.5" />Show on map</NuxtLink>
          </Button>
          <RbacTooltip
            v-for="action in statusActions"
            :key="action.label"
            :disabled="sharedReadOnly || !!action.refusal"
            :tooltip="sharedReadOnly ? SHARED_STATION_READ_ONLY : (action.refusal || '')"
          >
            <Button
              size="sm"
              variant="outline"
              class="h-8 gap-1.5 cursor-pointer"
              :disabled="sharedReadOnly || !!action.refusal || statusBusy"
              :data-testid="statusActionTestId(action)"
              @click="setStatus(action.status)"
            >
              <component :is="action.status === 'maintenance' ? Wrench : action.status === 'inactive' ? PowerOff : Play" class="size-3.5" />
              {{ action.label }}
            </Button>
          </RbacTooltip>
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
            <span class="max-sm:hidden">Refresh</span>
          </Button>
        </template>
        <template #tabs>
          <PageTabs v-model="tab" :tabs="tabs" aria-label="Station sections" id-prefix="machine" />
        </template>
      </PageHeader>

      <p v-if="statusError" role="alert" class="text-sm rounded-md border border-rose-600/40 bg-rose-500/10 text-rose-800 dark:text-rose-300 px-3 py-2">{{ statusError }}</p>

      <p v-if="isRetired" class="text-sm rounded-md border border-border bg-muted/40 px-3 py-2" data-testid="machine-retired">
        This station was {{ status.label.toLowerCase() }}<template v-if="machine.decommissionDate"> on {{ formatDate(machine.decommissionDate) }}</template><template v-if="machine.decommissionReason">: {{ machine.decommissionReason }}</template>.
      </p>

      <DynamicUiExtensions zone="MachineDetails" :context="{ machine_id: machine.id || machine.customIdentifier }" :station="machine" />

      <DetailLayout>
        <!-- Overview -->
        <div v-if="tab === 'overview'" id="machine-panel-overview" role="tabpanel" aria-labelledby="machine-tab-overview" class="space-y-6">
          <StationLivePanel :station-id="stationId" :handle="machine.pinnedObjectHandle || machine.customIdentifier" :line-id="machine.lineGroupId" />

          <PageSection title="Open tickets" :count="ticketsLoaded ? openTickets.length : null" flush>
            <template #actions>
              <NuxtLink :to="machinePath(stationRef, 'tickets')" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground" @click.prevent="tab = 'tickets'">All tickets of this station</NuxtLink>
            </template>
            <p v-if="!ticketsLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">Loading tickets…</p>
            <p v-else-if="ticketsError" class="px-4 py-6 text-sm text-muted-foreground">{{ ticketsError }}</p>
            <EmptyState v-else-if="openTickets.length === 0" compact title="No open ticket for this station.">
              <Button as-child size="sm" variant="outline" class="h-8"><NuxtLink :to="newTicketTo">New ticket for this station</NuxtLink></Button>
            </EmptyState>
            <DataTable
              v-else
              v-model:sort="ticketSort"
              :columns="overviewTicketColumns"
              :rows="openTickets.slice(0, 8)"
              :row-to="ticketTo"
              caption="Open tickets of this station"
              dense
            >
              <template #cell-ticketNumber="{ row }"><span class="font-mono text-xs text-muted-foreground">{{ row.ticketNumber }}</span></template>
              <template #cell-title="{ row }">
                <NuxtLink :to="ticketTo(row)" class="font-medium hover:underline">{{ row.title }}</NuxtLink>
                <span v-if="row.isLineStop" class="ml-2 text-xs font-medium text-rose-700 dark:text-rose-300">Line stop</span>
              </template>
              <template #cell-status="{ row }"><StatusBadge plain :tone="ticketStatus(row.status).tone" :label="ticketStatus(row.status).label" /></template>
              <template #cell-priority="{ row }"><StatusBadge plain :tone="ticketPriorityTone(row.priority)" :label="row.priority" /></template>
              <template #cell-createdAt="{ row }"><span :title="formatDateTime((row as any).createdAt)">{{ relativeTimeLabel((row as any).createdAt, now) }}</span></template>
              <template #cell-sla="{ row }">
                <span :class="slaOf(row).tone === 'breached' ? 'text-rose-700 dark:text-rose-300 font-medium' : slaOf(row).tone === 'due-soon' ? 'text-amber-800 dark:text-amber-300' : 'text-muted-foreground'">{{ slaOf(row).label }}</span>
              </template>
            </DataTable>
            <template v-if="openTickets.length > 8" #footer>
              <button type="button" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground cursor-pointer" @click="tab = 'tickets'">Show all {{ openTickets.length }} open tickets</button>
            </template>
          </PageSection>

          <StationControllersPanel :machine="machine" :tree="tree" />

          <PageSection v-if="machine.subMachines?.length" title="Sub-stations" :count="machine.subMachines.length" flush>
            <ul class="divide-y divide-border">
              <li v-for="sub in machine.subMachines" :key="sub.id" class="px-4 py-2 flex flex-wrap items-center justify-between gap-3 text-sm">
                <EntityLink kind="machine" :id="sub.id" :label="sub.displayName || sub.name || sub.customIdentifier" plain class="font-medium" />
                <span class="flex items-center gap-3 text-xs text-muted-foreground">
                  <span v-if="sub.machineType">{{ words(sub.machineType) }}</span>
                  <StatusBadge plain :tone="stationStatus(sub.status).tone" :label="stationStatus(sub.status).label" />
                </span>
              </li>
            </ul>
          </PageSection>
        </div>

        <!-- Tickets -->
        <div v-else-if="tab === 'tickets'" id="machine-panel-tickets" role="tabpanel" aria-labelledby="machine-tab-tickets" class="space-y-6">
          <PageSection title="Tickets" :count="shownTickets.length" flush>
            <template #actions>
              <ChipGroup v-model="ticketFilter" :options="ticketFilterOptions" size="sm" aria-label="Ticket state" />
              <Button as-child size="sm" variant="outline" class="h-8 gap-1.5">
                <NuxtLink :to="newTicketTo"><Plus class="size-3.5" />New ticket</NuxtLink>
              </Button>
            </template>
            <p v-if="!ticketsLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">Loading tickets…</p>
            <DataTable
              v-else
              v-model:sort="ticketSort"
              :columns="ticketColumns"
              :rows="shownTickets"
              :row-to="ticketTo"
              caption="Tickets of this station"
              :empty="ticketsError || (ticketFilter === 'open' ? 'No open ticket for this station.' : 'No ticket in this view.')"
              data-testid="machine-tickets"
            >
              <template #cell-ticketNumber="{ row }"><span class="font-mono text-xs text-muted-foreground">{{ row.ticketNumber }}</span></template>
              <template #cell-title="{ row }">
                <NuxtLink :to="ticketTo(row)" class="font-medium hover:underline">{{ row.title }}</NuxtLink>
                <span v-if="row.isLineStop" class="ml-2 text-xs font-medium text-rose-700 dark:text-rose-300">Line stop</span>
              </template>
              <template #cell-status="{ row }"><StatusBadge plain :tone="ticketStatus(row.status).tone" :label="ticketStatus(row.status).label" /></template>
              <template #cell-priority="{ row }"><StatusBadge plain :tone="ticketPriorityTone(row.priority)" :label="row.priority" /></template>
              <template #cell-assignee="{ row }">{{ (row as any).assignedTechnicianName || '—' }}</template>
              <template #cell-createdAt="{ row }"><span :title="formatDateTime((row as any).createdAt)">{{ relativeTimeLabel((row as any).createdAt, now) }}</span></template>
              <template #cell-sla="{ row }">
                <span :class="slaOf(row).tone === 'breached' ? 'text-rose-700 dark:text-rose-300 font-medium' : slaOf(row).tone === 'due-soon' ? 'text-amber-800 dark:text-amber-300' : 'text-muted-foreground'">{{ slaOf(row).label }}</span>
              </template>
            </DataTable>
            <template #footer>
              <NuxtLink :to="{ path: '/dashboard/tickets', query: { stationId } }" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">Open in the ticket board</NuxtLink>
            </template>
          </PageSection>

          <MentionedInTasksPanel kind="machine" :id="stationId" />
        </div>

        <!-- Hardware -->
        <div v-else-if="tab === 'hardware'" id="machine-panel-hardware" role="tabpanel" aria-labelledby="machine-tab-hardware" class="space-y-4">
          <StationHardwareTree :machine="machine" :tree="tree" :loading="treeLoading" />
          <p class="text-xs text-muted-foreground">
            Spare stock for this station is kept in the
            <NuxtLink :to="{ path: '/dashboard/inventory', query: { query: machine.customIdentifier || machine.name } }" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">inventory</NuxtLink>.
            To install a part here, open it in the inventory and choose <span class="font-medium text-foreground">Install on a station</span> (a serialized part) or <span class="font-medium text-foreground">Dispatch / Use Part</span> with this station (stock).
          </p>
        </div>

        <!-- 3D twin and schematic -->
        <div v-else-if="tab === 'twin'" id="machine-panel-twin" role="tabpanel" aria-labelledby="machine-tab-twin" class="space-y-6">
          <StationTwinPanel :machine="machine" :tree="tree" height="520px" @model-saved="applyModelUrl" />
          <PageSection title="Schematic" description="Kinematic, pneumatic and fieldbus topology of the station." flush>
            <div class="p-2">
              <StationPhysicalView :station-id="stationId" :station-name="title" />
            </div>
          </PageSection>
        </div>

        <!-- Coverage -->
        <div v-else-if="tab === 'coverage'" id="machine-panel-coverage" role="tabpanel" aria-labelledby="machine-tab-coverage" class="space-y-6">
          <PageSection title="Ticket routing" description="Who a new ticket for this station goes to right now.">
            <PropertyList
              v-if="resolution"
              :items="[
                { key: 'assignee', label: 'Assignee', value: resolution.effectiveAssigneeName, to: resolution.effectiveAssigneeId ? `/dashboard/users/${encodeURIComponent(resolution.effectiveAssigneeId)}` : null },
                { key: 'group', label: 'Team', value: resolution.effectiveGroupName, to: resolution.effectiveGroupId ? `/dashboard/personnel-groups/${encodeURIComponent(resolution.effectiveGroupId)}` : null },
                { key: 'recipe', label: 'Dispatch rule', value: resolution.recipeName, hint: resolution.technology },
                { key: 'fallback', label: 'On-call fallback', value: resolution.isOnCallFallback ? 'Yes' : 'No' },
                { key: 'reason', label: 'Why', value: resolution.resolutionReason }
              ]"
            />
            <p v-else class="text-sm text-muted-foreground">No routing could be resolved for this station.</p>
          </PageSection>

          <PageSection title="Escalation ladder" description="Who is notified when a ticket for this station stays open." flush>
            <template #actions>
              <SegmentedControl
                v-model="escalationPriority"
                size="sm"
                aria-label="Ticket priority"
                :options="[{ value: 'Critical', label: 'Critical' }, { value: 'High', label: 'High' }, { value: 'Medium', label: 'Medium' }, { value: 'Low', label: 'Low' }]"
              />
            </template>
            <p v-if="escalationError" class="px-4 py-6 text-sm text-muted-foreground">{{ escalationError }}</p>
            <p v-else-if="!escalation" class="px-4 py-6 text-sm text-muted-foreground" role="status">Loading the ladder…</p>
            <p v-else-if="ladder.length === 0" class="px-4 py-6 text-sm text-muted-foreground">No escalation level applies to {{ escalationPriority.toLowerCase() }} tickets.</p>
            <ol v-else class="divide-y divide-border" data-testid="machine-escalation-ladder">
              <li v-for="step in ladder" :key="step.levelId || step.level" class="px-4 py-2.5 grid grid-cols-[2rem_minmax(0,1fr)] sm:grid-cols-[2rem_7rem_minmax(0,1fr)] gap-x-3 gap-y-0.5 text-sm">
                <span class="tabular-nums text-muted-foreground">L{{ step.level }}</span>
                <span class="tabular-nums max-sm:col-start-2">after {{ minutes(step.thresholdMinutes) }}</span>
                <div class="min-w-0 max-sm:col-start-2">
                  <p class="font-medium">{{ step.name }} <span class="font-normal text-muted-foreground">· {{ step.targetLabel }}</span></p>
                  <p class="text-xs text-muted-foreground">
                    <template v-if="step.recipients?.length">
                      <template v-for="(person, i) in step.recipients" :key="person.id">
                        <span v-if="i">, </span><EntityLink kind="user" :id="person.id" :label="person.name" plain />
                      </template>
                    </template>
                    <template v-else>Nobody resolves to this target at the moment.</template>
                    <span> · {{ words(step.handover) }}</span>
                  </p>
                </div>
              </li>
            </ol>
            <template #footer>
              <NuxtLink to="/dashboard/escalations/matrix" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">Escalation matrix</NuxtLink>
            </template>
          </PageSection>

          <StationDedicationsPanel :machine="machine" @refresh="refresh" />
        </div>

        <!-- Lifecycle and history -->
        <div v-else id="machine-panel-lifecycle" role="tabpanel" aria-labelledby="machine-tab-lifecycle" class="space-y-6">
          <PageSection title="Service journal" :count="serviceLogsLoaded ? history.length : null" description="Repairs, machine-raised incidents and lifecycle changes, newest first." flush>
            <p v-if="!serviceLogsLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">Loading the journal…</p>
            <Timeline v-else :entries="history" empty="Nothing has been logged for this station yet." class="py-1" />
          </PageSection>

          <PageSection v-if="isRetired" title="Disposition">
            <PropertyList
              :items="[
                { label: 'Status', value: status.label },
                { label: 'Effective', value: formatDate(machine.decommissionDate) },
                { label: 'Reason', value: machine.decommissionReason },
                { label: 'Parts', value: words(machine.decommissionDisposition) }
              ]"
            />
          </PageSection>
          <RbacTooltip v-else-if="!canManageEndpoints" :disabled="true" :tooltip="RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT || 'Requires endpoint management rights.'">
            <p class="text-sm text-muted-foreground">Decommissioning a station requires endpoint management rights.</p>
          </RbacTooltip>
          <p v-else-if="sharedReadOnly" class="text-sm text-muted-foreground" data-testid="machine-shared-read-only">{{ SHARED_STATION_READ_ONLY }}</p>
          <StationLifecyclePanel v-else :machine="machine" @refresh="refresh" />
        </div>

        <template #rail>
          <PageSection title="Station" plain :level="3">
            <PropertyList :items="identity" hide-empty dense data-testid="machine-identity" />
          </PageSection>
          <PageSection title="Belongs to" plain :level="3">
            <PropertyList :items="hierarchy" hide-empty dense data-testid="machine-hierarchy" />
          </PageSection>
          <PageSection title="Responsible" plain :level="3">
            <PropertyList :items="ownership" dense />
            <div v-if="machine.responsibleTeams?.length" class="mt-2 text-sm">
              <p class="text-xs text-muted-foreground mb-1">Teams</p>
              <ul class="space-y-0.5">
                <li v-for="team in machine.responsibleTeams" :key="team.id">
                  <NuxtLink :to="`/dashboard/personnel-groups/${encodeURIComponent(team.id)}`" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">{{ team.name }}</NuxtLink>
                </li>
              </ul>
            </div>
            <button type="button" class="mt-2 text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground cursor-pointer" @click="tab = 'coverage'">Coverage and escalation</button>
          </PageSection>
          <PageSection title="Controllers" plain :level="3">
            <ul v-if="machine.controllers?.length" class="space-y-1 text-sm">
              <li v-for="c in machine.controllers" :key="c.id">
                <NuxtLink :to="controllerPath(c.id)" class="font-mono text-[13px] text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground inline-flex items-center gap-1.5">
                  <Activity class="size-3.5 text-muted-foreground" aria-hidden="true" />{{ c.hostname || c.name }}
                </NuxtLink>
              </li>
            </ul>
            <p v-else class="text-sm text-muted-foreground">None bound.</p>
          </PageSection>
        </template>
      </DetailLayout>
    </div>
  </div>
</template>
