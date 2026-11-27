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
import { formatMinutes, handoverLabel, localizedTargetLabel, type TicketEscalationState } from '~/utils/escalationMatrix'
import { useAppI18n } from '~/composables/useAppI18n'
import { ticketTitleText } from '~/utils/ticketGeneratedText'

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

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
const title = computed(() => machine.value?.displayName || machine.value?.name || machine.value?.customIdentifier || t('machines.page.station'))
const shortName = computed(() => machine.value?.name || machine.value?.customIdentifier || title.value)
const status = computed(() => stationStatus(machine.value?.status))
// A station without an organisation is read-only for organisation users: the backend answers 403 to its writes.
const SHARED_STATION_READ_ONLY = sharedRowReadOnlyReason('station')
const sharedReadOnly = computed(() => !!machine.value && rowChangeRefusal(machine.value, hasPlantWideAccess(userRole.value), 'station') !== null)
const isRetired = computed(() => ['decommissioned', 'dismantled'].includes(String(machine.value?.status || '').toLowerCase()))
/** "This station was decommissioned on <date>: <reason>." in the current language. */
const retiredText = computed(() => {
  const m = machine.value
  if (!m) return ''
  const params = { status: status.value.label.toLocaleLowerCase(), date: m.decommissionDate ? formatDate(m.decommissionDate) : '', reason: m.decommissionReason || '' }
  if (m.decommissionDate) return t(m.decommissionReason ? 'machines.page.retiredOnReason' : 'machines.page.retiredOn', params)
  return t(m.decommissionReason ? 'machines.page.retiredReason' : 'machines.page.retired', params)
})

usePageBreadcrumb(() => (machine.value ? shortName.value : ''), { title: () => (machine.value ? t('machines.page.breadcrumbTitle', { name: shortName.value }) : t('machines.page.machines')) })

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
/** Null while the tickets loaded; else the server's message, or '' for the generic one (shown in the current language). */
const ticketsError = ref<string | null>(null)

async function loadTickets() {
  try {
    const res = await $fetch<{ tickets: MaintenanceTicket[] }>('/api/tickets')
    allTickets.value = Array.isArray(res?.tickets) ? res.tickets : []
    ticketsError.value = null
  } catch (caught) {
    ticketsError.value = asFetchError(caught)?.message || ''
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
  { value: 'open', label: t('machines.page.tickets.filter.open'), count: openTickets.value.length },
  { value: 'closed', label: t('machines.page.tickets.filter.closed'), count: tickets.value.length - openTickets.value.length },
  { value: 'all', label: t('machines.page.tickets.filter.all'), count: tickets.value.length }
])

const now = ref(Date.now())
let clock: ReturnType<typeof setInterval> | null = null

const slaOf = (t: MaintenanceTicket) => {
  const due = (t as any).slaDueAt
  if (!due || !ticketIsOpen(t.status)) return { label: '—', tone: 'none' as const }
  return slaState(new Date(due).getTime() - now.value)
}

const ticketColumns = computed<DataTableColumn<MaintenanceTicket>[]>(() => [
  { key: 'ticketNumber', label: t('machines.page.tickets.ticket'), sortable: true, class: 'whitespace-nowrap' },
  { key: 'title', label: t('machines.page.tickets.title'), sortable: true, primary: true, class: 'min-w-48' },
  { key: 'status', label: t('machines.page.tickets.status'), sortable: true },
  { key: 'priority', label: t('machines.page.tickets.priority'), sortable: true, sortValue: t => PRIORITY_RANK[t.priority] ?? 9 },
  { key: 'assignee', label: t('machines.page.tickets.assignee'), sortable: true, sortValue: t => (t as any).assignedTechnicianName, hideBelow: 'lg' },
  { key: 'createdAt', label: t('machines.page.tickets.opened'), sortable: true, sortValue: t => Date.parse((t as any).createdAt) || null, class: 'whitespace-nowrap' },
  { key: 'sla', label: 'SLA', sortable: true, sortValue: t => Date.parse((t as any).slaDueAt) || null, class: 'whitespace-nowrap', hideBelow: 'md' }
])
const overviewTicketColumns = computed(() => ticketColumns.value.filter(c => c.key !== 'assignee'))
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
const entryType = (value: unknown) => tEnum('tickets.serviceLog.entryType', value, '')
/** What happened to the installed parts of a retired station, in the lifecycle form's words. */
const dispositionLabel = (value: unknown) => tEnum('machines.lifecycle.parts', value, '')
const history = computed<TimelineEntry[]>(() => serviceLogs.value.map(log => ({
  id: log.id,
  at: log.timestamp,
  title: log.summary || entryType(log.entryType) || t('machines.page.journal.entry'),
  detail: log.details,
  actor: log.author,
  kind: entryType(log.entryType),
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
const escalationError = ref<'' | 'forbidden' | 'failed'>('')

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
    escalationError.value = err?.statusCode === 403 ? 'forbidden' : 'failed'
  }
}

const ladder = computed(() => (escalation.value?.ladder ?? []).filter(step => step.enabled))

// ── Status change (maintenance, inactive, back into use) ────────────────────────────────────
const statusBusy = ref(false)
/** Null without an error; else the server's message, or '' for the generic one. */
const statusError = ref<string | null>(null)
// The changes the viewer's role may make are enabled; the others stay visible, disabled with who may (backend rule
// in `stationStatusActions`). Retiring is the lifecycle tab's decommission form.
const statusActions = computed(() => (machine.value ? stationStatusActions(machine.value.status, userRole.value) : []))
function statusActionTestId(action: StationStatusAction): string {
  if (action.kind === 'return-to-service') return 'machine-return-to-service'
  if (action.kind === 'set-inactive') return 'machine-set-inactive'
  if (action.kind === 'reactivate') return 'machine-reactivate'
  return 'machine-toggle-maintenance'
}
async function setStatus(next: StationStatusAction['status']) {
  if (!stationId.value) return
  statusBusy.value = true
  statusError.value = null
  try {
    await apiV1(`machine/${encodeURIComponent(stationId.value)}/status`, { method: 'PUT', body: { status: next } })
    await refresh()
  } catch (caught) {
    statusError.value = fetchErrorMessage(caught, '')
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
    { key: 'identifier', label: t('machines.page.rail.identifier'), value: m.customIdentifier, mono: true },
    { key: 'name', label: t('machines.page.rail.name'), value: m.name, hidden: !m.name || m.name === title.value },
    { key: 'type', label: t('machines.page.rail.type'), value: words(m.machineType) },
    { key: 'cell', label: t('machines.page.rail.cellType'), value: m.cellType, hidden: !m.cellType },
    { key: 'criticality', label: t('machines.page.rail.criticality'), value: x.criticality ? String(x.criticality).replace(/_/g, ' ') : '', hidden: !x.criticality },
    { key: 'technologies', label: t('machines.page.rail.technologies'), value: Array.isArray(x.technologies) ? x.technologies.join(', ') : '', hidden: !x.technologies?.length },
    { key: 'barcode', label: t('machines.page.rail.barcode'), value: x.barcode, mono: true, hidden: !x.barcode },
    { key: 'handle', label: t('machines.page.rail.floorPlanPin'), value: m.pinnedObjectHandle, mono: true },
    { key: 'organisation', label: t('machines.page.rail.organisation'), value: organizationLabel(m.organizationId) },
    { key: 'id', label: t('machines.page.rail.recordId'), value: m.id, mono: true }
  ]
})

const hierarchy = computed<PropertyItem[]>(() => {
  const m = machine.value || {}
  return [
    { key: 'bu', label: t('machines.page.rail.businessUnit'), value: m.businessUnitGroupName, to: groupLink(m.businessUnitGroupId) },
    { key: 'project', label: t('machines.page.rail.project'), value: m.projectGroupName, to: groupLink(m.projectGroupId) },
    { key: 'line', label: t('machines.page.rail.line'), value: m.lineGroupName || m.groupId, to: groupLink(m.lineGroupId) },
    { key: 'subline', label: t('machines.page.rail.subLine'), value: m.subLineGroupName, to: groupLink(m.subLineGroupId), hidden: !m.subLineGroupName },
    { key: 'parent', label: t('machines.page.rail.partOf'), value: m.parentMachineName, to: m.parentMachineId ? machinePath(m.parentMachineId) : null, hidden: !m.parentMachineId }
  ]
})

const ownership = computed<PropertyItem[]>(() => {
  const m = machine.value || {}
  return [
    { key: 'owner', label: t('machines.page.rail.owner'), value: m.owner, to: m.ownerUserId ? `/dashboard/users/${encodeURIComponent(m.ownerUserId)}` : null },
    { key: 'spoc', label: t('machines.page.rail.spoc'), value: m.spoc, to: m.spocUserId ? `/dashboard/users/${encodeURIComponent(m.spocUserId)}` : null },
    {
      key: 'technician', label: t('machines.page.rail.preferredTechnician'), value: m.preferredTechnicianName,
      to: m.preferredTechnicianId ? `/dashboard/users/${encodeURIComponent(m.preferredTechnicianId)}` : null
    }
  ]
})

const tabs = computed<PageTab<MachinePageTab>[]>(() => [
  { value: 'overview', label: t('machines.page.tabs.overview') },
  { value: 'tickets', label: t('machines.page.tabs.tickets'), count: ticketsLoaded.value ? openTickets.value.length : null },
  { value: 'hardware', label: t('machines.page.tabs.hardware'), count: tree.value ? partCount.value + controllerCount.value : null },
  { value: 'twin', label: t('machines.page.tabs.twin') },
  { value: 'coverage', label: t('machines.page.tabs.coverage') },
  { value: 'lifecycle', label: t('machines.page.tabs.lifecycle') }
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
    <SkeletonPage v-if="showSkeleton" variant="detail" :label="t('machines.page.loading')" />

    <PageState
      v-else-if="loadError && !machine"
      :kind="loadError.kind"
      :entity="t('machines.page.entity')"
      :message="loadError.message"
      back-to="/dashboard/machines"
      :back-label="t('machines.page.allMachines')"
      @retry="refresh"
    />

    <PageState
      v-else-if="!machine"
      kind="not-found"
      :entity="t('machines.page.entity')"
      :reference="stationRef"
      back-to="/dashboard/machines"
      :back-label="t('machines.page.allMachines')"
    />

    <div v-else class="space-y-6">
      <PageHeader :title="title" :icon="Factory" back-to="/dashboard/machines" :back-label="t('machines.page.machines')" test-id="machine-title">
        <template #status>
          <StatusBadge :tone="status.tone" :label="status.label" data-testid="machine-status" />
          <StatusBadge v-if="openTickets.length" tone="bad" :label="t('machines.page.openTicketCount', { count: openTickets.length })" />
        </template>
        <template #meta>
          <span v-if="machine.customIdentifier" class="font-mono text-[13px]">{{ machine.customIdentifier }}</span>
          <span v-if="machine.machineType">{{ words(machine.machineType) }}</span>
          <NuxtLink v-if="machine.lineGroupId" :to="groupLink(machine.lineGroupId)!" class="hover:underline">{{ machine.lineGroupName || machine.groupId }}</NuxtLink>
          <span v-else-if="machine.groupId">{{ machine.groupId }}</span>
        </template>
        <template #actions>
          <Button as-child size="sm" class="h-8 gap-1.5">
            <NuxtLink :to="newTicketTo" data-testid="machine-new-ticket"><Plus class="size-3.5" />{{ t('machines.page.newTicket') }}</NuxtLink>
          </Button>
          <Button v-if="machine.pinnedObjectHandle" as-child size="sm" variant="outline" class="h-8 gap-1.5">
            <NuxtLink :to="{ path: '/dashboard/map', query: { stationId: machine.pinnedObjectHandle } }"><MapPin class="size-3.5" />{{ t('machines.page.showOnMap') }}</NuxtLink>
          </Button>
          <RbacTooltip
            v-for="action in statusActions"
            :key="action.kind"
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
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" :aria-label="t('common.actions.refresh')" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
            <span class="max-sm:hidden">{{ t('common.actions.refresh') }}</span>
          </Button>
        </template>
        <template #tabs>
          <PageTabs v-model="tab" :tabs="tabs" :aria-label="t('machines.page.sections')" id-prefix="machine" />
        </template>
      </PageHeader>

      <p v-if="statusError !== null" role="alert" class="text-sm rounded-md border border-rose-600/40 bg-rose-500/10 text-rose-800 dark:text-rose-300 px-3 py-2">{{ statusError || t('machines.page.statusFailed') }}</p>

      <p v-if="isRetired" class="text-sm rounded-md border border-border bg-muted/40 px-3 py-2" data-testid="machine-retired">
        {{ retiredText }}
      </p>

      <DynamicUiExtensions zone="MachineDetails" :context="{ machine_id: machine.id || machine.customIdentifier }" :station="machine" />

      <DetailLayout>
        <!-- Overview -->
        <div v-if="tab === 'overview'" id="machine-panel-overview" role="tabpanel" aria-labelledby="machine-tab-overview" class="space-y-6">
          <StationLivePanel :station-id="stationId" :handle="machine.pinnedObjectHandle || machine.customIdentifier" :line-id="machine.lineGroupId" />

          <PageSection :title="t('machines.page.tickets.openTitle')" :count="ticketsLoaded ? openTickets.length : null" flush>
            <template #actions>
              <NuxtLink :to="machinePath(stationRef, 'tickets')" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground" @click.prevent="tab = 'tickets'">{{ t('machines.page.tickets.allOfStation') }}</NuxtLink>
            </template>
            <p v-if="!ticketsLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">{{ t('machines.page.tickets.loading') }}</p>
            <p v-else-if="ticketsError !== null" class="px-4 py-6 text-sm text-muted-foreground">{{ ticketsError || t('machines.page.tickets.loadFailed') }}</p>
            <EmptyState v-else-if="openTickets.length === 0" compact :title="t('machines.page.tickets.noneOpen')">
              <Button as-child size="sm" variant="outline" class="h-8"><NuxtLink :to="newTicketTo">{{ t('machines.page.tickets.newForStation') }}</NuxtLink></Button>
            </EmptyState>
            <DataTable
              v-else
              v-model:sort="ticketSort"
              :columns="overviewTicketColumns"
              :rows="openTickets.slice(0, 8)"
              :row-to="ticketTo"
              :caption="t('machines.page.tickets.openCaption')"
              dense
            >
              <template #cell-ticketNumber="{ row }"><span class="font-mono text-xs text-muted-foreground">{{ row.ticketNumber }}</span></template>
              <template #cell-title="{ row }">
                <NuxtLink :to="ticketTo(row)" class="font-medium hover:underline">{{ ticketTitleText(row) }}</NuxtLink>
                <span v-if="row.isLineStop" class="ml-2 text-xs font-medium text-rose-700 dark:text-rose-300">{{ t('machines.page.tickets.lineStop') }}</span>
              </template>
              <template #cell-status="{ row }"><StatusBadge plain :tone="ticketStatus(row.status).tone" :label="ticketStatus(row.status).label" /></template>
              <template #cell-priority="{ row }"><StatusBadge plain :tone="ticketPriorityTone(row.priority)" :label="tEnum('tickets.priority', row.priority)" /></template>
              <template #cell-createdAt="{ row }"><span :title="formatDateTime((row as any).createdAt)">{{ relativeTimeLabel((row as any).createdAt, now) }}</span></template>
              <template #cell-sla="{ row }">
                <span :class="slaOf(row).tone === 'breached' ? 'text-rose-700 dark:text-rose-300 font-medium' : slaOf(row).tone === 'due-soon' ? 'text-amber-800 dark:text-amber-300' : 'text-muted-foreground'">{{ slaOf(row).label }}</span>
              </template>
            </DataTable>
            <template v-if="openTickets.length > 8" #footer>
              <button type="button" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground cursor-pointer" @click="tab = 'tickets'">{{ t('machines.page.tickets.showAll', { count: openTickets.length }) }}</button>
            </template>
          </PageSection>

          <StationControllersPanel :machine="machine" :tree="tree" />

          <PageSection v-if="machine.subMachines?.length" :title="t('machines.page.subStations')" :count="machine.subMachines.length" flush>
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
          <PageSection :title="t('machines.page.tickets.sectionTitle')" :count="shownTickets.length" flush>
            <template #actions>
              <ChipGroup v-model="ticketFilter" :options="ticketFilterOptions" size="sm" :aria-label="t('machines.page.tickets.filterLabel')" />
              <Button as-child size="sm" variant="outline" class="h-8 gap-1.5">
                <NuxtLink :to="newTicketTo"><Plus class="size-3.5" />{{ t('machines.page.newTicket') }}</NuxtLink>
              </Button>
            </template>
            <p v-if="!ticketsLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">{{ t('machines.page.tickets.loading') }}</p>
            <DataTable
              v-else
              v-model:sort="ticketSort"
              :columns="ticketColumns"
              :rows="shownTickets"
              :row-to="ticketTo"
              :caption="t('machines.page.tickets.caption')"
              :empty="ticketsError !== null ? (ticketsError || t('machines.page.tickets.loadFailed')) : (ticketFilter === 'open' ? t('machines.page.tickets.noneOpen') : t('machines.page.tickets.noneInView'))"
              data-testid="machine-tickets"
            >
              <template #cell-ticketNumber="{ row }"><span class="font-mono text-xs text-muted-foreground">{{ row.ticketNumber }}</span></template>
              <template #cell-title="{ row }">
                <NuxtLink :to="ticketTo(row)" class="font-medium hover:underline">{{ ticketTitleText(row) }}</NuxtLink>
                <span v-if="row.isLineStop" class="ml-2 text-xs font-medium text-rose-700 dark:text-rose-300">{{ t('machines.page.tickets.lineStop') }}</span>
              </template>
              <template #cell-status="{ row }"><StatusBadge plain :tone="ticketStatus(row.status).tone" :label="ticketStatus(row.status).label" /></template>
              <template #cell-priority="{ row }"><StatusBadge plain :tone="ticketPriorityTone(row.priority)" :label="tEnum('tickets.priority', row.priority)" /></template>
              <template #cell-assignee="{ row }">{{ (row as any).assignedTechnicianName || '—' }}</template>
              <template #cell-createdAt="{ row }"><span :title="formatDateTime((row as any).createdAt)">{{ relativeTimeLabel((row as any).createdAt, now) }}</span></template>
              <template #cell-sla="{ row }">
                <span :class="slaOf(row).tone === 'breached' ? 'text-rose-700 dark:text-rose-300 font-medium' : slaOf(row).tone === 'due-soon' ? 'text-amber-800 dark:text-amber-300' : 'text-muted-foreground'">{{ slaOf(row).label }}</span>
              </template>
            </DataTable>
            <template #footer>
              <NuxtLink :to="{ path: '/dashboard/tickets', query: { stationId } }" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">{{ t('machines.page.tickets.openBoard') }}</NuxtLink>
            </template>
          </PageSection>

          <MentionedInTasksPanel kind="machine" :id="stationId" />
        </div>

        <!-- Hardware -->
        <div v-else-if="tab === 'hardware'" id="machine-panel-hardware" role="tabpanel" aria-labelledby="machine-tab-hardware" class="space-y-4">
          <StationHardwareTree :machine="machine" :tree="tree" :loading="treeLoading" />
          <p class="text-xs text-muted-foreground">
            {{ t('machines.page.hardware.spareBefore') }}
            <NuxtLink :to="{ path: '/dashboard/inventory', query: { query: machine.customIdentifier || machine.name } }" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">{{ t('machines.page.hardware.inventory') }}</NuxtLink>{{ t('machines.page.hardware.spareAfter') }}
            {{ t('machines.page.hardware.installBefore') }} <span class="font-medium text-foreground">{{ t('inventory.item.install') }}</span> {{ t('machines.page.hardware.installMiddle') }} <span class="font-medium text-foreground">{{ t('inventory.item.use') }}</span> {{ t('machines.page.hardware.installAfter') }}
          </p>
        </div>

        <!-- 3D twin and schematic -->
        <div v-else-if="tab === 'twin'" id="machine-panel-twin" role="tabpanel" aria-labelledby="machine-tab-twin" class="space-y-6">
          <StationTwinPanel :machine="machine" :tree="tree" height="520px" @model-saved="applyModelUrl" />
          <PageSection :title="t('machines.page.schematic.title')" :description="t('machines.page.schematic.description')" flush>
            <div class="p-2">
              <StationPhysicalView :station-id="stationId" :station-name="title" />
            </div>
          </PageSection>
        </div>

        <!-- Coverage -->
        <div v-else-if="tab === 'coverage'" id="machine-panel-coverage" role="tabpanel" aria-labelledby="machine-tab-coverage" class="space-y-6">
          <PageSection :title="t('machines.page.coverage.routingTitle')" :description="t('machines.page.coverage.routingDescription')">
            <PropertyList
              v-if="resolution"
              :items="[
                { key: 'assignee', label: t('machines.page.coverage.assignee'), value: resolution.effectiveAssigneeName, to: resolution.effectiveAssigneeId ? `/dashboard/users/${encodeURIComponent(resolution.effectiveAssigneeId)}` : null },
                { key: 'group', label: t('machines.page.coverage.team'), value: resolution.effectiveGroupName, to: resolution.effectiveGroupId ? `/dashboard/personnel-groups/${encodeURIComponent(resolution.effectiveGroupId)}` : null },
                { key: 'recipe', label: t('machines.page.coverage.dispatchRule'), value: resolution.recipeName, hint: resolution.technology },
                { key: 'fallback', label: t('machines.page.coverage.onCallFallback'), value: resolution.isOnCallFallback ? t('common.words.yes') : t('common.words.no') },
                { key: 'reason', label: t('machines.page.coverage.why'), value: resolution.resolutionReason }
              ]"
            />
            <p v-else class="text-sm text-muted-foreground">{{ t('machines.page.coverage.noRouting') }}</p>
          </PageSection>

          <PageSection :title="t('machines.page.coverage.ladderTitle')" :description="t('machines.page.coverage.ladderDescription')" flush>
            <template #actions>
              <SegmentedControl
                v-model="escalationPriority"
                size="sm"
                :aria-label="t('machines.page.coverage.priority')"
                :options="(['Critical', 'High', 'Medium', 'Low'] as const).map(value => ({ value, label: tEnum('tickets.priority', value) }))"
              />
            </template>
            <p v-if="escalationError" class="px-4 py-6 text-sm text-muted-foreground">{{ escalationError === 'forbidden' ? t('machines.page.coverage.ladderForbidden') : t('machines.page.coverage.ladderFailed') }}</p>
            <p v-else-if="!escalation" class="px-4 py-6 text-sm text-muted-foreground" role="status">{{ t('machines.page.coverage.loadingLadder') }}</p>
            <p v-else-if="ladder.length === 0" class="px-4 py-6 text-sm text-muted-foreground">{{ t('machines.page.coverage.noLevel', { priority: tEnum('tickets.priority', escalationPriority).toLocaleLowerCase() }) }}</p>
            <ol v-else class="divide-y divide-border" data-testid="machine-escalation-ladder">
              <li v-for="step in ladder" :key="step.levelId || step.level" class="px-4 py-2.5 grid grid-cols-[2rem_minmax(0,1fr)] sm:grid-cols-[2rem_7rem_minmax(0,1fr)] gap-x-3 gap-y-0.5 text-sm">
                <span class="tabular-nums text-muted-foreground">L{{ step.level }}</span>
                <span class="tabular-nums max-sm:col-start-2">{{ t('machines.page.coverage.after', { duration: formatMinutes(step.thresholdMinutes) }) }}</span>
                <div class="min-w-0 max-sm:col-start-2">
                  <p class="font-medium">{{ step.name }} <span class="font-normal text-muted-foreground">· {{ localizedTargetLabel(step.targetKind, step.targetValue, step.targetLabel) }}</span></p>
                  <p class="text-xs text-muted-foreground">
                    <template v-if="step.recipients?.length">
                      <template v-for="(person, i) in step.recipients" :key="person.id">
                        <span v-if="i">, </span><EntityLink kind="user" :id="person.id" :label="person.name" plain />
                      </template>
                    </template>
                    <template v-else>{{ t('machines.page.coverage.nobody') }}</template>
                    <span> · {{ handoverLabel(step.handover) }}</span>
                  </p>
                </div>
              </li>
            </ol>
            <template #footer>
              <NuxtLink to="/dashboard/escalations/matrix" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">{{ t('machines.page.coverage.matrix') }}</NuxtLink>
            </template>
          </PageSection>

          <StationDedicationsPanel :machine="machine" @refresh="refresh" />
        </div>

        <!-- Lifecycle and history -->
        <div v-else id="machine-panel-lifecycle" role="tabpanel" aria-labelledby="machine-tab-lifecycle" class="space-y-6">
          <PageSection :title="t('machines.page.journal.title')" :count="serviceLogsLoaded ? history.length : null" :description="t('machines.page.journal.description')" flush>
            <p v-if="!serviceLogsLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">{{ t('machines.page.journal.loading') }}</p>
            <Timeline v-else :entries="history" :empty="t('machines.page.journal.empty')" class="py-1" />
          </PageSection>

          <PageSection v-if="isRetired" :title="t('machines.page.disposition.title')">
            <PropertyList
              :items="[
                { label: t('machines.page.disposition.status'), value: status.label },
                { label: t('machines.page.disposition.effective'), value: formatDate(machine.decommissionDate) },
                { label: t('machines.page.disposition.reason'), value: machine.decommissionReason },
                { label: t('machines.page.disposition.parts'), value: dispositionLabel(machine.decommissionDisposition) }
              ]"
            />
          </PageSection>
          <RbacTooltip v-else-if="!canManageEndpoints" :disabled="true" :tooltip="RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT || t('machines.page.decommissionRights')">
            <p class="text-sm text-muted-foreground">{{ t('machines.page.decommissionRequires') }}</p>
          </RbacTooltip>
          <p v-else-if="sharedReadOnly" class="text-sm text-muted-foreground" data-testid="machine-shared-read-only">{{ SHARED_STATION_READ_ONLY }}</p>
          <StationLifecyclePanel v-else :machine="machine" @refresh="refresh" />
        </div>

        <template #rail>
          <PageSection :title="t('machines.page.rail.station')" plain :level="3">
            <PropertyList :items="identity" hide-empty dense data-testid="machine-identity" />
          </PageSection>
          <PageSection :title="t('machines.page.rail.belongsTo')" plain :level="3">
            <PropertyList :items="hierarchy" hide-empty dense data-testid="machine-hierarchy" />
          </PageSection>
          <PageSection :title="t('machines.page.rail.responsible')" plain :level="3">
            <PropertyList :items="ownership" dense />
            <div v-if="machine.responsibleTeams?.length" class="mt-2 text-sm">
              <p class="text-xs text-muted-foreground mb-1">{{ t('machines.page.rail.teams') }}</p>
              <ul class="space-y-0.5">
                <li v-for="team in machine.responsibleTeams" :key="team.id">
                  <NuxtLink :to="`/dashboard/personnel-groups/${encodeURIComponent(team.id)}`" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">{{ team.name }}</NuxtLink>
                </li>
              </ul>
            </div>
            <button type="button" class="mt-2 text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground cursor-pointer" @click="tab = 'coverage'">{{ t('machines.page.rail.coverageLink') }}</button>
          </PageSection>
          <PageSection :title="t('machines.page.rail.controllers')" plain :level="3">
            <ul v-if="machine.controllers?.length" class="space-y-1 text-sm">
              <li v-for="c in machine.controllers" :key="c.id">
                <NuxtLink :to="controllerPath(c.id)" class="font-mono text-[13px] text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground inline-flex items-center gap-1.5">
                  <Activity class="size-3.5 text-muted-foreground" aria-hidden="true" />{{ c.hostname || c.name }}
                </NuxtLink>
              </li>
            </ul>
            <p v-else class="text-sm text-muted-foreground">{{ t('machines.page.rail.noneBound') }}</p>
          </PageSection>
        </template>
      </DetailLayout>
    </div>
  </div>
</template>
