<script setup lang="ts">
/**
 * One client PC / controller on its own page: /dashboard/clients/<id | hostname>.
 *
 * Tabs (`?tab=`): overview (resources, the stations it controls, PLC drivers, what the agent
 * reported about the system), agent (lifecycle timeline, crash reports), software (registered
 * components and installed packages), commands (send a signed command, the stored agent events).
 * The facts rail (identity, network, map pin, certificate, teams) stays beside every tab.
 *
 * Data: the shared fleet store (`useControllers`: 5 s poll plus `TelemetryReceived` /
 * `AgentLifecycleChanged` hub events), the stored agent events and crash reports of this PC.
 */
import { apiV1 } from '~/utils/apiV1'
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { Plug, Eye, MapPin, Monitor, RefreshCw, Send } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import PageHeader from '~/components/common/PageHeader.vue'
import PageTabs, { type PageTab } from '~/components/common/PageTabs.vue'
import PageSection from '~/components/common/PageSection.vue'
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
import TimeSeriesChart from '~/components/charts/TimeSeriesChart.vue'
import AgentLifecycleTimeline from '~/components/controllers/AgentLifecycleTimeline.vue'
import AgentClockWarning from '~/components/controllers/AgentClockWarning.vue'
import PlcDriverHealthPanel from '~/components/controllers/PlcDriverHealthPanel.vue'
import ControllerCommandModal from '~/components/controllers/ControllerCommandModal.vue'
import RemoteQuickViewModal from '~/components/controllers/RemoteQuickViewModal.vue'
import ClientPcOrganizationAction from '~/components/controllers/ClientPcOrganizationAction.vue'
import ClientPcOrganizationClaim from '~/components/controllers/ClientPcOrganizationClaim.vue'
import PluginAppliedConfinement from '~/components/plugins/PluginAppliedConfinement.vue'
import PluginControlDialog from '~/components/plugins/PluginControlDialog.vue'
import { PLUGIN_COMPONENT_PREFIX, luaCountersLine, pluginRunState, reportedPlugins, runtimeLabel, type PluginManifest, type ReportedPlugin } from '~/utils/agentPlugins'
import { PLUGIN_OPERATION_LABELS, pluginControlsFor, type PluginControlOperation } from '~/utils/pluginControl'
import { ORGANIZATIONLESS_CONTROL_HINT, mayControlClientPc } from '~/utils/organizationlessControl'
import AgentCrashReportsPanel from '~/components/diagnostics/AgentCrashReportsPanel.vue'
import MapPinningDialog from '~/components/dashboard/MapPinningDialog.vue'
import { useControllers } from '~/composables/useControllers'
import { useStations } from '~/composables/useStations'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { useTabQuery } from '~/composables/useTabQuery'
import { useAgentLifecycleHistory } from '~/composables/useAgentLifecycleHistory'
import { useOrganizationNames } from '~/composables/useOrganizationNames'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { resolveControllerSelection } from '~/utils/deepLinkQueries'
import { mergeTimelines } from '~/utils/agentLifecycle'
import { agentEventSourceLabel } from '~/utils/agentEvents'
import { controllerState } from '~/utils/stationStatus'
import { formatDateTime, relativeTimeLabel } from '~/utils/dateFormat'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { toast } from 'vue-sonner'
import { useRowWriteAccess } from '~/composables/useRowWriteAccess'
import { SegmentedControl } from '~/components/ui/segmented-control'
import {
  COMMAND_FILTERS, HISTORY_WINDOWS, commandActor, commandState, commandTypeLabel, historyPointNoun, historySamples, historyStart, retentionNote, seriesOf,
  sortCommands, windowMs, withLiveReports,
  type AgentCommandItem, type ClientPcMetricsResponse, type CommandFilter, type HistoryWindow, type ResourceSample
} from '~/utils/clientPcHistory'
import { controllerPath, type ControllerPageTab } from '~/utils/entityLinks'
import type { TableSort } from '~/utils/dataTable'
import type { IndustrialController } from '~/types/domain'

definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const controllerRef = computed(() => {
  const raw = route.params?.id
  return String(Array.isArray(raw) ? raw[0] : raw ?? '')
})

const { controllers, isLoading, error: fleetError, fetchControllers, updateControllerPin } = useControllers()
const { stations, fetchStations, updateStationPin } = useStations()
const { canManageEndpoints, canExecuteRemote, canAdministerSystem, canManagePlugins } = useRbacPermission()
// Organisation names instead of ids; a PC without one is visible to every organisation.
const { names: organizationNames, organizationLabel } = useOrganizationNames()

/**
 * By id, then by hostname (links from tickets and alarms often only know the hostname). A hostname that
 * several client PCs carry opens none of them: the page lists them to choose from (`candidates`).
 */
const selection = computed(() => resolveControllerSelection(controllers.value, controllerRef.value, controllerRef.value))
const controller = computed<IndustrialController | null>(() => selection.value.controller)
const candidates = computed<IndustrialController[]>(() => selection.value.candidates)
const { showSkeleton, track } = useInitialLoad(() => !!controller.value)

const hostname = computed(() => controller.value?.hostname || controller.value?.name || 'Controller')
usePageBreadcrumb(() => (controller.value ? hostname.value : ''), { title: () => (controller.value ? `${hostname.value} · Client PCs` : 'Client PCs') })

const TAB_VALUES: readonly ControllerPageTab[] = ['overview', 'agent', 'software', 'commands']
const tab = useTabQuery<ControllerPageTab>(TAB_VALUES, 'overview')

const now = ref(Date.now())
let clock: ReturnType<typeof setInterval> | null = null

const state = computed(() => controllerState(controller.value?.lastOnline, now.value))
const meta = computed<Record<string, any>>(() => {
  const m = controller.value?.systemMetadata
  return m && typeof m === 'object' ? m : {}
})

// ── Lifecycle ───────────────────────────────────────────────────────────────
const controllerId = computed(() => controller.value?.id ?? null)
const lifecycleHistory = useAgentLifecycleHistory(controllerId)
const lifecycleTimeline = computed(() => mergeTimelines(lifecycleHistory.entries.value, controller.value?.agentLifecycleTimeline))
const agentVersion = computed(() => lifecycleTimeline.value.find(e => e.agentVersion)?.agentVersion ?? '')

// ── Resources: the stored history of the chosen window, followed by the live reports ─
// History: GET /api/v1/ClientPc/{id}/metrics (per-minute points, or buckets for longer windows; minutes
// without a report are absent and show as gaps). Live: the reports received while this page is open,
// appended after the last history point. A backend without the route (404) leaves the live reports
// alone, as the page worked before the history existed.
const samples = ref<ResourceSample[]>([])
const MAX_SAMPLES = 360
watch(
  () => [controller.value?.id, controller.value?.lastOnline, controller.value?.telemetry?.cpuUsagePercent, controller.value?.telemetry?.ramUsagePercent] as const,
  ([id, seen, cpu, ram], previous) => {
    if (!id) return
    if (previous && previous[0] !== id) samples.value = []
    if (typeof cpu !== 'number' && typeof ram !== 'number') return
    const t = seen ? Date.parse(seen) : Date.now()
    const last = samples.value.at(-1)
    if (!Number.isFinite(t) || (last && t <= last.t)) return
    samples.value = [...samples.value, { t, cpu: typeof cpu === 'number' ? cpu : null, ram: typeof ram === 'number' ? ram : null }].slice(-MAX_SAMPLES)
  },
  { immediate: true }
)

const historyWindow = ref<HistoryWindow>('1h')
const history = ref<ClientPcMetricsResponse | null>(null)
/** `available`: the route answered; `missing`: 404 (no history on this backend); `failed`: another error. */
const historyState = ref<'loading' | 'available' | 'missing' | 'failed'>('loading')
const historyRequested = ref<{ from: number; to: number } | null>(null)
let historySeq = 0
async function loadHistory() {
  const id = controllerId.value
  if (!id) return
  const seq = ++historySeq
  const to = Date.now()
  const from = to - windowMs(historyWindow.value)
  try {
    const response = await apiV1<ClientPcMetricsResponse>(`ClientPc/${encodeURIComponent(id)}/metrics`, {
      query: { from: new Date(from).toISOString(), to: new Date(to).toISOString(), resolution: 'auto' }
    })
    if (seq !== historySeq) return
    history.value = response && Array.isArray(response.points) ? response : null
    historyRequested.value = { from, to }
    historyState.value = history.value ? 'available' : 'failed'
  } catch (caught) {
    if (seq !== historySeq) return
    history.value = null
    historyRequested.value = null
    historyState.value = asFetchError(caught)?.statusCode === 404 ? 'missing' : 'failed'
  }
}
const hasHistory = computed(() => historyState.value === 'available' && !!history.value)
const resourceSamples = computed(() => hasHistory.value
  ? withLiveReports(historySamples(history.value!.points), samples.value, historyRequested.value?.from ?? null)
  : samples.value)
const series = (key: 'cpu' | 'ram') => seriesOf(resourceSamples.value, key)
/**
 * The chart covers the chosen window up to now (history), or just the reports seen (live only). It starts where
 * the kept history starts: days older than the retention are not drawn as gaps.
 */
const chartWindow = computed(() => hasHistory.value && historyRequested.value
  ? { from: historyStart(historyRequested.value.from, history.value!), to: Math.max(now.value, historyRequested.value.to), resolutionMs: (history.value!.resolutionSeconds || 60) * 1000 }
  : { from: null, to: null, resolutionMs: null })
const resourcesNote = computed(() => {
  if (hasHistory.value) {
    const noun = historyPointNoun(history.value!.resolutionSeconds)
    const cut = historyRequested.value ? retentionNote(historyRequested.value.from, history.value!, formatDateTime) : ''
    return `Stored ${noun} of the agent's reports, then the reports received while this page is open. Minutes without a report are gaps.${cut ? ` ${cut}` : ''}`
  }
  if (historyState.value === 'failed') return 'The stored history could not be loaded; the trends cover the reports received while this page is open.'
  return 'Averages from the agent\'s reports; the trends cover the reports received while this page is open.'
})
const emptyChartText = computed(() => hasHistory.value ? 'No report was stored in this window.' : 'The trend starts with the next agent report.')

const disk = computed(() => {
  const d = controller.value?.freeDiskSpace as any
  const drives = d?.drives ?? d?.Drives
  return {
    total: (d?.totalFreeGB ?? d?.TotalFreeGB) as number | undefined,
    os: (d?.osDriveFreeGB ?? d?.OsDriveFreeGB) as number | undefined,
    drives: drives && typeof drives === 'object'
      ? Object.entries(drives).filter(([, v]) => typeof v === 'number').map(([name, free]) => ({ name, free: free as number }))
      : []
  }
})
const percent = (v: number | null | undefined) => (typeof v === 'number' && Number.isFinite(v) ? v.toFixed(1) : '—')
const gb = (v: number | null | undefined) => (typeof v === 'number' && Number.isFinite(v) ? `${v.toFixed(1)} GB` : '—')
const loadTone = (v: number | null | undefined, warn: number, bad: number) =>
  typeof v !== 'number' ? '' : v > bad ? 'text-rose-700 dark:text-rose-300' : v > warn ? 'text-amber-800 dark:text-amber-300' : ''

// ── Stations it controls ────────────────────────────────────────────────────
const controlled = computed(() => {
  const list = controller.value?.controlledMachines ?? []
  return list.map((m) => {
    const station = stations.value.find((s: any) => s.id === m.id) as any
    return {
      id: m.id,
      name: station?.displayName || m.name,
      customIdentifier: m.customIdentifier || station?.customIdentifier || '',
      line: station?.lineGroupName || station?.groupId || '',
      status: station?.status || 'active'
    }
  })
})
const stationSort = ref<TableSort | null>({ key: 'customIdentifier', dir: 'asc' })
const stationColumns: DataTableColumn[] = [
  { key: 'name', label: 'Station', sortable: true },
  { key: 'customIdentifier', label: 'Identifier', sortable: true, class: 'font-mono' },
  { key: 'line', label: 'Line', sortable: true, hideBelow: 'md' }
]

// ── What the agent reported about the system ────────────────────────────────
const humanize = (key: string) => key.replace(/[_-]+/g, ' ').replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/\s+/g, ' ').trim()
const stringify = (value: unknown): string => {
  if (value === null || value === undefined) return ''
  if (typeof value === 'string') return value
  if (typeof value === 'number' || typeof value === 'boolean') return String(value)
  if (Array.isArray(value)) return value.map(v => stringify(v)).filter(Boolean).join(', ')
  // Nested report (e.g. Disks: { "C:": { SizeGB: 256, ... } }): "C: Size GB 256, Caption C: (OS); D: ..."
  // instead of raw JSON.
  try {
    return Object.entries(value as Record<string, unknown>)
      .map(([key, v]) => (v !== null && typeof v === 'object'
        ? `${key} ${Object.entries(v as Record<string, unknown>).map(([k, x]) => `${humanize(k)} ${stringify(x)}`).join(', ')}`
        : `${humanize(key)} ${stringify(v)}`))
      .join('; ')
  } catch { return String(value) }
}
/** Keys with their own place on the page (rail, PLC section, lifecycle, packages). */
const PLACED = new Set(['AdsPlcMemory', 'RemoteAccess', 'BeckhoffRT', 'IPAddress', 'ipAddress', 'PlcDrivers', 'plcDrivers', 'AgentLifecycle',
  'OsVersion', 'OperatingSystem', 'MACAddress', 'MachineIdentifier', 'AdOuPath', 'VlanId', 'VlanName', 'Subnet', 'Domain', 'InstalledPackages', 'ControlledStations'])
const reported = computed<PropertyItem[]>(() => Object.entries(meta.value)
  .filter(([key, value]) => !PLACED.has(key) && stringify(value) !== '')
  .map(([key, value]) => ({ key, label: humanize(key), value: stringify(value) })))

const plc = computed<PropertyItem[]>(() => {
  const p = meta.value.AdsPlcMemory as Record<string, any> | undefined
  const rt = (controller.value?.telemetry?.beckhoffRT || meta.value.BeckhoffRT) as Record<string, any> | undefined
  const items: PropertyItem[] = []
  if (p && typeof p === 'object') {
    items.push(
      { key: 'ams', label: 'AMS Net ID', value: p.AmsNetId ? `${p.AmsNetId}${p.AmsPort ? `:${p.AmsPort}` : ''}` : '', mono: true },
      { key: 'symbol', label: 'Last PLC symbol', value: stringify(p.SymbolName), mono: true, hint: stringify(p.PlcTypeName) || null },
      { key: 'quality', label: 'Data quality', value: stringify(p.Quality).replace(/^Quality/, '') },
      { key: 'updated', label: 'Last PLC block', value: p.LastUpdated ? relativeTimeLabel(p.LastUpdated, now.value) : '' }
    )
  }
  if (rt && typeof rt === 'object') {
    for (const [key, value] of Object.entries(rt)) items.push({ key: `rt-${key}`, label: humanize(key), value: stringify(value) })
  }
  return items.filter(i => i.value !== '')
})

// ── Software: registered components and installed packages ──────────────────
// Plugins are reported as components named `plugin:<id>` whose data is the plugin's status (state,
// health, applied OS confinement); they get their own section instead of a row among the hardware.
const plugins = computed<ReportedPlugin[]>(() => reportedPlugins(controller.value?.inventoryItems as any[]))
const pluginColumns: DataTableColumn<ReportedPlugin>[] = [
  { key: 'name', label: 'Plugin', sortable: true },
  { key: 'version', label: 'Version', sortable: true, class: 'whitespace-nowrap' },
  { key: 'state', label: 'State', sortable: true, sortValue: p => pluginRunState(p).label },
  { key: 'runtime', label: 'Runtime', sortable: true, sortValue: p => runtimeLabel(p) },
  { key: 'confinement', label: 'Confinement' }
]
const pluginSort = ref<TableSort | null>({ key: 'name', dir: 'asc' })

// Plugin controls (signed PLUGIN_CONTROL through POST /api/clients/{id}/plugin-control): EndpointConfigManagement, and on a
// client PC without an organisation system administrators only (the backend refuses everyone else).
// The controls column is not shown without EndpointConfigManagement.
const pluginControlBlocked = computed(() => controller.value && !mayControlClientPc(controller.value.organizationId, canAdministerSystem.value)
  ? ORGANIZATIONLESS_CONTROL_HINT
  : '')
// Send command follows the backend (AgentCommandController): EndpointConfigManagement, and on a client PC without an
// organisation system administrators only. The button used to be enabled for a controls engineer on the shared PC,
// where the backend refuses (review r10); the commands list answers such a tenant 404, so it is not asked.
const commandBlockedReason = computed(() => {
  if (!canManageEndpoints.value) return RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT
  return pluginControlBlocked.value
})
const pluginColumnsShown = computed<DataTableColumn<ReportedPlugin>[]>(() => canManageEndpoints.value
  ? [...pluginColumns, { key: 'controls', label: 'Controls', class: 'whitespace-nowrap' }]
  : pluginColumns)
const pluginControl = ref<{ plugin: ReportedPlugin; operation: PluginControlOperation } | null>(null)
const pluginControlOpen = ref(false)
function openPluginControl(plugin: ReportedPlugin, operation: PluginControlOperation) {
  pluginControl.value = { plugin, operation }
  pluginControlOpen.value = true
}
// The configure form is built from the registered manifest's schema; reading it needs PluginManagement. Built-in
// plugins and callers without that policy get a JSON editor instead.
const registeredManifests = ref<PluginManifest[]>([])
async function loadRegisteredManifests() {
  if (!canManagePlugins.value || registeredManifests.value.length) return
  try {
    const rows = await apiV1<PluginManifest[]>('Plugin')
    registeredManifests.value = Array.isArray(rows) ? rows : []
  } catch {
    registeredManifests.value = []
  }
}
const pluginControlSchema = computed(() => {
  const plugin = pluginControl.value?.plugin
  if (!plugin || plugin.isBuiltIn) return null
  const matches = registeredManifests.value.filter(m => String(m.pluginId).toLowerCase() === plugin.pluginId.toLowerCase())
  return (matches.find(m => m.version === plugin.version) ?? matches[0])?.configurationSchema ?? null
})
watch(() => pluginControlOpen.value && pluginControl.value?.operation === 'configure', (configuring) => { if (configuring) void loadRegisteredManifests() })

const components = computed(() => (controller.value?.inventoryItems ?? []).filter((item: any) => !String(item?.name ?? '').startsWith(PLUGIN_COMPONENT_PREFIX)).map((item: any) => ({
  id: item.id,
  name: item.displayName || item.name,
  type: humanize(item.itemType || ''),
  details: item.metadata && typeof item.metadata === 'object'
    ? Object.entries(item.metadata).filter(([, v]) => v !== null && v !== '' && typeof v !== 'object').slice(0, 5).map(([k, v]) => `${humanize(k)} ${v}`).join(' · ')
    : ''
})))
const componentColumns: DataTableColumn[] = [
  { key: 'name', label: 'Component', sortable: true },
  { key: 'type', label: 'Type', sortable: true },
  { key: 'details', label: 'Reported', class: 'text-muted-foreground' }
]
const packageFilter = ref('')
const packages = computed(() => {
  const raw = meta.value.InstalledPackages
    ?? (controller.value?.inventoryItems ?? []).find((i: any) => i.name === 'Software')?.metadata?.InstalledPackages
  const list: Array<{ name: string; version: string }> = (Array.isArray(raw) ? raw : []).map((p: any) =>
    typeof p === 'string' ? { name: p, version: '' } : { name: String(p?.Name ?? p?.name ?? ''), version: String(p?.Version ?? p?.version ?? '') })
    .filter(p => p.name)
  const q = packageFilter.value.trim().toLowerCase()
  return q ? list.filter(p => p.name.toLowerCase().includes(q)) : list
})
const packageSort = ref<TableSort | null>({ key: 'name', dir: 'asc' })

// ── Stored agent events (everything the agent sent that the backend kept) ───
interface AgentEvent { id: string; source?: string; level?: string; message?: string; timestamp?: string; phase?: string | null }
const events = ref<AgentEvent[]>([])
const eventsLoaded = ref(false)
const eventsError = ref('')
async function loadEvents() {
  const id = controllerId.value
  if (!id) return
  try {
    const rows = await apiV1<AgentEvent[]>(`ClientPc/${encodeURIComponent(id)}/agent-events`, { query: { take: 100 } })
    if (controllerId.value === id) events.value = Array.isArray(rows) ? rows : []
    eventsError.value = ''
  } catch (caught) {
    const err = asFetchError(caught)
    eventsError.value = err?.statusCode === 403 ? 'Your role cannot read the agent event log.' : 'The agent event log could not be loaded.'
  } finally {
    eventsLoaded.value = true
  }
}
const eventEntries = computed<TimelineEntry[]>(() => events.value.map(e => ({
  id: e.id,
  at: e.timestamp,
  title: e.message || agentEventSourceLabel(e.source) || 'Event',
  kind: agentEventSourceLabel(e.source),
  tone: /error|critical|fatal/i.test(e.level || '') ? 'bad' : /warn/i.test(e.level || '') ? 'warn' : 'neutral'
})))

// ── Commands queued for the agent (GET /api/v1/AgentCommand/{id}) ──────────
// `available`: listed; `forbidden`: the role lacks endpoint configuration (403); `failed`: anything else, a 404
// included (it used to hide the section silently, review r10: the list failed on a shared client PC with no message).
const commands = ref<AgentCommandItem[]>([])
const commandFilter = ref<CommandFilter>('all')
const commandsState = ref<'loading' | 'available' | 'forbidden' | 'failed'>('loading')
const commandsError = ref('')
let commandsSeq = 0
async function loadCommands() {
  const id = controllerId.value
  if (!id) return
  const seq = ++commandsSeq
  try {
    const response = await apiV1<{ items: AgentCommandItem[] }>(`AgentCommand/${encodeURIComponent(id)}`, { query: { status: commandFilter.value, limit: 50 } })
    if (seq !== commandsSeq) return
    commands.value = Array.isArray(response?.items) ? response.items : []
    commandsState.value = 'available'
  } catch (caught) {
    if (seq !== commandsSeq) return
    const status = asFetchError(caught)?.statusCode
    commands.value = []
    commandsState.value = status === 403 || status === 401 ? 'forbidden' : 'failed'
    // The backend answers a tenant 404 for a client PC without an organisation (it may belong to any organisation).
    commandsError.value = status === 404 && controller.value && !controller.value.organizationId
      ? 'This client PC has no organisation: its commands are listed for platform administrators only.'
      : fetchErrorMessage(caught, 'The commands could not be loaded.')
  }
}
const commandRows = computed(() => sortCommands(commands.value))
const commandColumns: DataTableColumn<AgentCommandItem>[] = [
  { key: 'summary', label: 'Command', class: 'min-w-56' },
  { key: 'status', label: 'State' },
  { key: 'createdAt', label: 'Queued', class: 'whitespace-nowrap' },
  { key: 'deliveredAt', label: 'Delivered', class: 'whitespace-nowrap', hideBelow: 'md' }
]

// ── Actions ─────────────────────────────────────────────────────────────────
const commandOpen = ref(false)
const remoteOpen = ref(false)
const pinOpen = ref(false)
// A shared client PC (no organisation) is read-only for organisation users (403 on its update, the pin included).
const { refusal: rowRefusal } = useRowWriteAccess()
const pcReadOnlyReason = computed(() => (controller.value ? rowRefusal(controller.value, 'client PC') : null))
const refreshing = ref(false)

async function refresh() {
  refreshing.value = true
  try {
    await Promise.all([fetchControllers(true), fetchStations(), loadEvents(), loadCommands(), loadHistory(), lifecycleHistory.load()])
  } finally {
    refreshing.value = false
  }
}

async function onPin(type: 'machine' | 'client' | 'lateral', targetId: string, associatedIds: string[], customHandle?: string) {
  const handle = customHandle || controller.value?.pinnedObjectHandle || ''
  if (!handle && type !== 'lateral') return
  try {
    if (type === 'client') await updateControllerPin(targetId, handle, associatedIds)
    else if (type === 'machine') await updateStationPin(targetId, handle, associatedIds)
    await Promise.all([fetchControllers(true), fetchStations()])
  } catch (e) {
    // The server's reason: a shared station or client PC is read-only for organisation users (403).
    toast.error(fetchErrorMessage(e, 'The floor-plan pin could not be saved.'))
  }
}
async function onUnpin(type: 'machine' | 'client', targetId: string) {
  try {
    if (type === 'client') await updateControllerPin(targetId, '')
    else await updateStationPin(targetId, '')
    await Promise.all([fetchControllers(true), fetchStations()])
  } catch (e) {
    toast.error(fetchErrorMessage(e, 'The pin could not be removed.'))
  }
}

// ── Facts rail ──────────────────────────────────────────────────────────────
const identity = computed<PropertyItem[]>(() => {
  const c = controller.value
  if (!c) return []
  return [
    { key: 'hostname', label: 'Hostname', value: c.hostname, mono: true },
    { key: 'ip', label: 'IP address', value: c.ipAddress || meta.value.IPAddress, mono: true },
    { key: 'mac', label: 'MAC address', value: c.macAddress, mono: true },
    { key: 'vlan', label: 'VLAN', value: meta.value.VlanId != null ? `${meta.value.VlanId}${meta.value.VlanName ? ` · ${meta.value.VlanName}` : ''}` : '', hidden: meta.value.VlanId == null },
    { key: 'subnet', label: 'Subnet', value: meta.value.Subnet, mono: true, hidden: !meta.value.Subnet },
    { key: 'os', label: 'Operating system', value: meta.value.OperatingSystem || c.osVersion || meta.value.OsVersion },
    { key: 'agent', label: 'Agent version', value: agentVersion.value },
    { key: 'machineIdentifier', label: 'Agent identity', value: c.machineIdentifier, mono: true, hidden: !c.machineIdentifier },
    { key: 'domain', label: 'Domain', value: meta.value.Domain, hidden: !meta.value.Domain },
    { key: 'ou', label: 'Directory OU', value: c.adOuPath, mono: true, hidden: !c.adOuPath },
    { key: 'certificate', label: 'Certificate', value: (c as any).certificateThumbprint, mono: true, hint: (c as any).certificateProfileName || null, hidden: !(c as any).certificateThumbprint },
    { key: 'organisation', label: 'Organisation', value: organizationLabel(c.organizationId) },
    { key: 'id', label: 'Record id', value: c.id, mono: true }
  ]
})

const tabs = computed<PageTab<ControllerPageTab>[]>(() => [
  { value: 'overview', label: 'Overview' },
  { value: 'agent', label: 'Agent', count: lifecycleTimeline.value.length || null },
  { value: 'software', label: 'Software', count: (components.value.length + plugins.value.length) || null },
  { value: 'commands', label: 'Commands & events' }
])

watch(controllerId, (id, previous) => {
  if (!id || id === previous) return
  events.value = []
  eventsLoaded.value = false
  commands.value = []
  commandsState.value = 'loading'
  history.value = null
  historyState.value = 'loading'
  if (tab.value === 'commands') { void loadEvents(); void loadCommands() }
})
watch([tab, controllerId], ([current, id]) => {
  if (current === 'commands' && id && !eventsLoaded.value) void loadEvents()
  if (current === 'commands' && id && commandsState.value === 'loading') void loadCommands()
}, { immediate: true })
watch(commandFilter, () => { void loadCommands() })
watch([controllerId, historyWindow], ([id]) => { if (id) void loadHistory() }, { immediate: true })

onMounted(() => {
  clock = setInterval(() => { now.value = Date.now() }, 15_000)
  void track(Promise.all([fetchControllers(controllers.value.length > 0), fetchStations()]))
})
onUnmounted(() => { if (clock) clearInterval(clock) })
</script>

<template>
  <div class="pb-12" data-testid="controller-page">
    <SkeletonPage v-if="showSkeleton || (isLoading && !controller)" variant="detail" label="Loading the controller…" />

    <PageState
      v-else-if="fleetError && !controller"
      :kind="/401|403|forbidden|unauthor/i.test(fleetError) ? 'forbidden' : 'error'"
      entity="controller"
      :message="/401|403|forbidden|unauthor/i.test(fleetError) ? '' : fleetError"
      back-to="/dashboard/clients"
      back-label="All client PCs"
      @retry="refresh"
    />

    <section v-else-if="!controller && candidates.length > 1" class="mx-auto max-w-2xl py-12 space-y-4" data-testid="controller-chooser">
      <div class="text-center space-y-2">
        <h1 class="text-lg font-semibold text-foreground">Several client PCs are named "{{ controllerRef }}"</h1>
        <p class="text-sm text-muted-foreground">
          Choose the one you mean. Host names are not unique: a re-imaged PC keeps its old record, and another agent can report the same name.
        </p>
      </div>
      <ul class="divide-y divide-border rounded-lg border border-border bg-card">
        <li v-for="c in candidates" :key="c.id" :data-testid="`controller-choice-${c.id}`">
          <NuxtLink :to="{ path: controllerPath(c.id), query: route.query }" class="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 px-4 py-3 hover:bg-muted/50">
            <span class="font-medium text-foreground">{{ c.hostname || c.name }}</span>
            <span class="text-xs text-muted-foreground">Last seen {{ relativeTimeLabel(c.lastOnline, now) }}</span>
            <span class="w-full flex flex-wrap gap-x-4 text-xs text-muted-foreground font-mono">
              <span>{{ c.macAddress || 'No MAC address' }}</span>
              <span v-if="c.machineIdentifier">{{ c.machineIdentifier }}</span>
              <span>{{ c.id }}</span>
            </span>
          </NuxtLink>
        </li>
      </ul>
      <div class="text-center">
        <Button as-child size="sm" variant="outline">
          <NuxtLink to="/dashboard/clients" data-testid="controller-chooser-back">All client PCs</NuxtLink>
        </Button>
      </div>
    </section>

    <PageState
      v-else-if="!controller"
      kind="not-found"
      entity="controller"
      :reference="controllerRef"
      back-to="/dashboard/clients"
      back-label="All client PCs"
    />

    <div v-else class="space-y-6">
      <PageHeader :title="hostname" :icon="Monitor" back-to="/dashboard/clients" back-label="Client PCs" test-id="controller-title">
        <template #status>
          <StatusBadge :tone="state.tone" :label="state.label" data-testid="controller-state" />
        </template>
        <template #meta>
          <span>Last seen {{ relativeTimeLabel(controller.lastOnline, now) }}</span>
          <span v-if="controller.ipAddress" class="font-mono text-[13px]">{{ controller.ipAddress }}</span>
          <span v-if="controlled.length">{{ controlled.length }} station{{ controlled.length === 1 ? '' : 's' }}</span>
        </template>
        <template #actions>
          <RbacTooltip :disabled="!canExecuteRemote" :tooltip="RBAC_TOOLTIPS.REMOTE_EXECUTION">
            <Button size="sm" class="h-8 gap-1.5 cursor-pointer" :disabled="!canExecuteRemote" data-testid="controller-remote" @click="remoteOpen = true">
              <Eye class="size-3.5" />Remote view
            </Button>
          </RbacTooltip>
          <RbacTooltip :disabled="!!commandBlockedReason" :tooltip="commandBlockedReason">
            <Button size="sm" variant="outline" class="h-8 gap-1.5 cursor-pointer" :disabled="!!commandBlockedReason" data-testid="controller-command" @click="commandOpen = true">
              <Send class="size-3.5" />Send command
            </Button>
          </RbacTooltip>
          <Button v-if="controller.pinnedObjectHandle" as-child size="sm" variant="outline" class="h-8 gap-1.5">
            <NuxtLink :to="{ path: '/dashboard/map', query: { stationId: controller.pinnedObjectHandle } }"><MapPin class="size-3.5" />Show on map</NuxtLink>
          </Button>
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
            <span class="max-sm:hidden">Refresh</span>
          </Button>
        </template>
        <template #tabs>
          <PageTabs v-model="tab" :tabs="tabs" aria-label="Controller sections" id-prefix="controller" />
        </template>
      </PageHeader>

      <AgentClockWarning :offset-seconds="controller.agentClockOffsetSeconds" />

      <DetailLayout>
        <!-- Overview -->
        <div v-if="tab === 'overview'" id="controller-panel-overview" role="tabpanel" aria-labelledby="controller-tab-overview" class="space-y-6">
          <PageSection title="Resources" :description="resourcesNote" data-testid="controller-resources">
            <template v-if="hasHistory" #actions>
              <SegmentedControl v-model="historyWindow" :options="HISTORY_WINDOWS" aria-label="Time window" size="sm" data-testid="controller-history-window" />
            </template>
            <div class="grid grid-cols-1 md:grid-cols-2 gap-x-8 gap-y-5">
              <div class="min-w-0">
                <div class="flex items-baseline justify-between">
                  <span class="text-xs text-muted-foreground">CPU load</span>
                  <span class="text-lg font-semibold tabular-nums" :class="loadTone(controller.telemetry?.cpuUsagePercent, 65, 85)">{{ percent(controller.telemetry?.cpuUsagePercent) }} <span class="text-xs font-normal text-muted-foreground">%</span></span>
                </div>
                <ClientOnly>
                  <TimeSeriesChart
                    v-if="series('cpu').length > 1"
                    :points="series('cpu')" label="CPU load" unit="%" :height="120"
                    :from="chartWindow.from" :to="chartWindow.to" :resolution-ms="chartWindow.resolutionMs"
                    data-chart="cpu"
                  />
                  <p v-else class="h-[120px] flex items-center justify-center text-xs text-muted-foreground" data-testid="controller-chart-empty">{{ emptyChartText }}</p>
                </ClientOnly>
              </div>
              <div class="min-w-0">
                <div class="flex items-baseline justify-between">
                  <span class="text-xs text-muted-foreground">Memory in use</span>
                  <span class="text-lg font-semibold tabular-nums" :class="loadTone(controller.telemetry?.ramUsagePercent, 75, 90)">{{ percent(controller.telemetry?.ramUsagePercent) }} <span class="text-xs font-normal text-muted-foreground">%</span></span>
                </div>
                <ClientOnly>
                  <TimeSeriesChart
                    v-if="series('ram').length > 1"
                    :points="series('ram')" label="Memory in use" unit="%" :height="120"
                    :from="chartWindow.from" :to="chartWindow.to" :resolution-ms="chartWindow.resolutionMs"
                    data-chart="ram"
                  />
                  <p v-else class="h-[120px] flex items-center justify-center text-xs text-muted-foreground" data-testid="controller-chart-empty">{{ emptyChartText }}</p>
                </ClientOnly>
              </div>
            </div>
            <dl class="mt-4 pt-4 border-t border-border flex flex-wrap gap-x-8 gap-y-2 text-sm">
              <div><dt class="text-xs text-muted-foreground">Free disk space</dt><dd class="tabular-nums">{{ gb(disk.total) }}</dd></div>
              <div v-if="disk.os !== undefined">
                <dt class="text-xs text-muted-foreground">OS drive</dt>
                <dd class="tabular-nums" :class="disk.os < 10 ? 'text-amber-800 dark:text-amber-300 font-medium' : ''">{{ gb(disk.os) }}<span v-if="disk.os < 10" class="ml-1.5 text-xs">low</span></dd>
              </div>
              <div v-for="d in disk.drives" :key="d.name"><dt class="text-xs text-muted-foreground font-mono">{{ d.name }}</dt><dd class="tabular-nums">{{ gb(d.free) }}</dd></div>
            </dl>
          </PageSection>

          <PageSection title="Stations it controls" :count="controlled.length" flush data-testid="controller-stations">
            <EmptyState v-if="controlled.length === 0" compact title="This controller is not bound to a station." description="Bind it from the floor-plan pin dialog or from a station's page." />
            <DataTable
              v-else
              v-model:sort="stationSort"
              :columns="stationColumns"
              :rows="controlled"
              :row-to="(s: any) => `/dashboard/machines/${s.id}`"
              caption="Stations this controller controls"
              dense
            >
              <template #cell-name="{ row }"><EntityLink kind="machine" :id="row.id" :label="row.name" plain class="font-medium" /></template>
            </DataTable>
          </PageSection>

          <PageSection title="PLC drivers">
            <PlcDriverHealthPanel :system-metadata="controller.systemMetadata" />
            <PropertyList v-if="plc.length" :items="plc" />
          </PageSection>

          <PageSection v-if="reported.length" title="Reported by the agent" :count="reported.length" description="Everything else in the agent's last system report.">
            <PropertyList :items="reported" />
          </PageSection>
        </div>

        <!-- Agent -->
        <div v-else-if="tab === 'agent'" id="controller-panel-agent" role="tabpanel" aria-labelledby="controller-tab-agent" class="space-y-6">
          <!-- The timeline carries its own heading and state. -->
          <PageSection>
            <AgentLifecycleTimeline
              :entries="lifecycleTimeline"
              :state="controller.agentLifecycle?.state"
              :has-more="lifecycleHistory.hasMore.value"
              :loading="lifecycleHistory.loading.value"
              :error="lifecycleHistory.error.value"
              :older-failed="lifecycleHistory.olderFailed.value"
              @load-older="lifecycleHistory.loadOlder()"
              @retry="lifecycleHistory.load()"
            />
          </PageSection>
          <PageSection v-if="canManageEndpoints" title="Crash reports">
            <AgentCrashReportsPanel :client-pc-id="controller.id" />
          </PageSection>
        </div>

        <!-- Software -->
        <div v-else-if="tab === 'software'" id="controller-panel-software" role="tabpanel" aria-labelledby="controller-tab-software" class="space-y-6">
          <PageSection title="Registered components" :count="components.length" flush>
            <DataTable :columns="componentColumns" :rows="components" caption="Registered components" empty="The agent has not registered any component." dense />
          </PageSection>
          <PageSection title="Plugins" :count="plugins.length" description="What the agent reports about its plugins: run state, runtime (a process, a Lua script in the agent, or built in) and the confinement it applied (OS confinement for a process, the Lua sandbox for a Lua plugin)." flush data-testid="controller-plugins">
            <EmptyState
              v-if="!plugins.length"
              compact
              :icon="Plug"
              title="The agent has not reported any plugin."
              description="Installed and built-in plugins appear here with the agent's next inventory report (component plugin:<id>). An agent without plugins reports none."
            />
            <DataTable v-else v-model:sort="pluginSort" :columns="pluginColumnsShown" :rows="plugins" row-key="pluginId" caption="Plugins reported by the agent">
              <template #cell-name="{ row }">
                <span class="font-medium text-foreground">{{ row.name }}</span>
                <span class="block font-mono text-xs text-muted-foreground">{{ row.pluginId }}</span>
                <span class="block text-xs text-muted-foreground">{{ [row.isBuiltIn ? 'built-in' : row.isSigned ? 'signed' : 'unsigned', row.kind].filter(Boolean).join(' · ') }}</span>
              </template>
              <template #cell-version="{ row }">
                <span class="tabular-nums">{{ row.version || '—' }}</span>
                <span v-if="row.previousVersion" class="block text-xs text-muted-foreground">rollback: {{ row.previousVersion }}</span>
              </template>
              <template #cell-state="{ row }">
                <StatusBadge plain :tone="pluginRunState(row).tone" :label="pluginRunState(row).label" />
                <span v-if="row.detail || row.lastError || row.healthDetail" class="block text-xs text-muted-foreground [overflow-wrap:anywhere]">{{ row.detail || row.lastError || row.healthDetail }}</span>
                <span v-if="row.restarts" class="block text-xs text-muted-foreground tabular-nums">{{ row.restarts }} {{ row.restarts === 1 ? 'restart' : 'restarts' }}</span>
              </template>
              <template #cell-runtime="{ row }">
                <span :data-testid="`plugin-runtime-${row.pluginId}`">{{ runtimeLabel(row) }}</span>
                <span v-if="luaCountersLine(row.lua)" class="block text-xs text-muted-foreground tabular-nums" :data-testid="`plugin-lua-counters-${row.pluginId}`">{{ luaCountersLine(row.lua) }}</span>
                <span v-if="row.lua?.lastError" class="block text-xs text-rose-800 dark:text-rose-300 [overflow-wrap:anywhere]" :title="row.lua.lastErrorUtc ?? undefined">Last error: {{ row.lua.lastError }}</span>
              </template>
              <template #cell-confinement="{ row }"><PluginAppliedConfinement :confinement="row.confinement" :built-in="row.isBuiltIn" compact /></template>
              <template #cell-controls="{ row }">
                <div class="flex flex-wrap gap-1" :data-testid="`plugin-controls-${row.pluginId}`" :title="pluginControlBlocked || undefined">
                  <template v-if="pluginControlsFor(row).lifecycle">
                    <Button v-for="op in (['start', 'stop', 'restart'] as const)" :key="op" type="button" size="sm" variant="outline" class="h-7 px-2 text-xs" :disabled="!!pluginControlBlocked" :data-testid="`plugin-${op}-${row.pluginId}`" @click="openPluginControl(row, op)">{{ PLUGIN_OPERATION_LABELS[op] }}</Button>
                  </template>
                  <Button v-if="pluginControlsFor(row).rollback" type="button" size="sm" variant="outline" class="h-7 px-2 text-xs" :disabled="!!pluginControlBlocked" :data-testid="`plugin-rollback-${row.pluginId}`" @click="openPluginControl(row, 'rollback')">Roll back to {{ row.previousVersion }}</Button>
                  <Button type="button" size="sm" variant="outline" class="h-7 px-2 text-xs" :disabled="!!pluginControlBlocked" :data-testid="`plugin-configure-${row.pluginId}`" @click="openPluginControl(row, 'configure')">Configure</Button>
                </div>
                <span v-if="pluginControlBlocked" class="block max-w-56 text-xs text-muted-foreground whitespace-normal">{{ pluginControlBlocked }}</span>
              </template>
            </DataTable>
          </PageSection>
          <PageSection title="Installed packages" :count="packages.length" flush>
            <template #actions>
              <Input v-model="packageFilter" type="search" aria-label="Filter packages" placeholder="Filter packages" class="h-8 w-48 text-sm bg-background" />
            </template>
            <div class="max-h-[32rem] overflow-y-auto">
              <DataTable
                v-model:sort="packageSort"
                :columns="[{ key: 'name', label: 'Package', sortable: true }, { key: 'version', label: 'Version', sortable: true, class: 'font-mono' }]"
                :rows="packages"
                row-key="name"
                caption="Installed packages"
                :empty="packageFilter ? 'No package matches the filter.' : 'The agent did not report installed packages.'"
                dense
              />
            </div>
          </PageSection>
        </div>

        <!-- Commands and events -->
        <div v-else id="controller-panel-commands" role="tabpanel" aria-labelledby="controller-tab-commands" class="space-y-6">
          <PageSection title="Send a command" description="Configuration updates and file checks are signed by the backend and delivered to the agent.">
            <RbacTooltip :disabled="!!commandBlockedReason" :tooltip="commandBlockedReason">
              <Button size="sm" class="h-8 gap-1.5 cursor-pointer" :disabled="!!commandBlockedReason" @click="commandOpen = true"><Send class="size-3.5" />Send command</Button>
            </RbacTooltip>
          </PageSection>
          <PageSection
            title="Commands"
            :count="commandsState === 'available' ? commandRows.length : null"
            description="Signed commands queued for this agent, queued ones first (latest 50). The agent picks a command up with its next contact and then reports whether it ran it; commands of an agent too old to report that stay Delivered."
            flush
            data-testid="controller-commands"
          >
            <template v-if="commandsState === 'available' || commandsState === 'failed'" #actions>
              <SegmentedControl v-model="commandFilter" :options="COMMAND_FILTERS" aria-label="Command state" size="sm" data-testid="controller-command-filter" />
            </template>
            <p v-if="commandsState === 'loading'" class="px-4 py-6 text-sm text-muted-foreground" role="status">Loading commands…</p>
            <p v-else-if="commandsState === 'forbidden'" class="px-4 py-6 text-sm text-muted-foreground" data-testid="controller-commands-forbidden">
              Your role cannot see this agent's commands. The list needs endpoint configuration: engineering roles and platform administrators.
            </p>
            <p v-else-if="commandsState === 'failed'" class="px-4 py-6 text-sm text-muted-foreground" data-testid="controller-commands-failed" role="alert">{{ commandsError || 'The commands could not be loaded.' }}</p>
            <DataTable
              v-else
              :columns="commandColumns"
              :rows="commandRows"
              caption="Commands queued for this agent"
              :empty="commandFilter === 'all' ? 'No command has been queued for this agent.' : `No ${commandFilter} command.`"
            >
              <template #cell-summary="{ row }">
                <span class="font-medium text-foreground [overflow-wrap:anywhere]">{{ row.summary || commandTypeLabel(row.type) }}</span>
                <span class="block font-mono text-xs text-muted-foreground">{{ row.type }}</span>
              </template>
              <template #cell-status="{ row }">
                <StatusBadge plain :tone="commandState(row).tone" :label="commandState(row).label" />
                <span v-if="commandState(row).detail" class="block text-xs text-muted-foreground [overflow-wrap:anywhere]">{{ commandState(row).detail }}</span>
              </template>
              <template #cell-createdAt="{ row }">
                <span class="tabular-nums">{{ formatDateTime(row.createdAt) }}</span>
                <span class="block text-xs text-muted-foreground">by {{ commandActor(row) }}</span>
              </template>
              <template #cell-deliveredAt="{ row }">
                <span v-if="row.deliveredAt" class="tabular-nums">{{ formatDateTime(row.deliveredAt) }}</span>
                <span v-else-if="row.status === 'delivered'" class="text-muted-foreground" title="Delivered before delivery times were recorded">time not recorded</span>
                <span v-else class="text-muted-foreground">—</span>
              </template>
            </DataTable>
          </PageSection>
          <PageSection title="Agent events" :count="eventsLoaded ? eventEntries.length : null" description="What the agent reported and the backend stored (latest 100)." flush>
            <p v-if="!eventsLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">Loading events…</p>
            <p v-else-if="eventsError" class="px-4 py-6 text-sm text-muted-foreground">{{ eventsError }}</p>
            <Timeline v-else :entries="eventEntries" empty="No event has been stored for this controller." class="py-1" />
          </PageSection>
        </div>

        <template #rail>
          <PageSection title="Controller" plain :level="3">
            <PropertyList :items="identity" hide-empty dense data-testid="controller-identity">
              <template #value-certificate="{ item }">
                <NuxtLink :to="`/dashboard/admin/pki/certificates/${encodeURIComponent(String(item.value))}`" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground break-all">{{ item.value }}</NuxtLink>
                <span v-if="item.hint" class="block text-xs text-muted-foreground font-sans">{{ item.hint }}</span>
              </template>
            </PropertyList>
            <p class="mt-1 text-xs text-muted-foreground">Last report {{ formatDateTime(controller.lastOnline) }}</p>
            <!-- An organisation's pre-registration waiting for a system administrator (review r9 B-4). -->
            <ClientPcOrganizationClaim
              :controller="controller"
              @confirmed="() => fetchControllers(true)"
            />
            <!-- Assign / move between organisations: system administrators only (backend SystemAdministration). -->
            <ClientPcOrganizationAction
              v-if="canAdministerSystem"
              :controller-id="controller.id"
              :organization-id="controller.organizationId"
              :organizations="organizationNames"
              @moved="() => fetchControllers(true)"
            />
          </PageSection>

          <PageSection title="Floor plan" plain :level="3">
            <p v-if="controller.pinnedObjectHandle" class="text-sm">
              Pinned at <span class="font-mono text-[13px]">{{ controller.pinnedObjectHandle }}</span>
            </p>
            <p v-else class="text-sm text-muted-foreground">Not pinned to the floor plan.</p>
            <div class="mt-2 flex flex-wrap gap-2">
              <NuxtLink v-if="controller.pinnedObjectHandle" :to="{ path: '/dashboard/map', query: { stationId: controller.pinnedObjectHandle } }" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">Show on map</NuxtLink>
              <button v-if="canManageEndpoints && !pcReadOnlyReason" type="button" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground cursor-pointer" data-testid="controller-pin" @click="pinOpen = true">
                {{ controller.pinnedObjectHandle ? 'Change pin or stations' : 'Pin and bind stations' }}
              </button>
              <span v-else-if="canManageEndpoints" class="text-xs text-muted-foreground" data-testid="controller-pin-read-only">{{ pcReadOnlyReason }}</span>
            </div>
          </PageSection>

          <PageSection title="Responsible teams" plain :level="3">
            <ul v-if="controller.responsibleTeams?.length" class="space-y-0.5 text-sm">
              <li v-for="team in controller.responsibleTeams" :key="team.id">
                <NuxtLink :to="`/dashboard/personnel-groups/${encodeURIComponent(team.id)}`" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">{{ team.name }}</NuxtLink>
              </li>
            </ul>
            <p v-else class="text-sm text-muted-foreground">None assigned.</p>
          </PageSection>
        </template>
      </DetailLayout>

      <PluginControlDialog
        :open="pluginControlOpen"
        :client-pc-id="controller.id"
        :client-pc-name="hostname"
        :organization-id="controller.organizationId"
        :plugin="pluginControl?.plugin ?? null"
        :operation="pluginControl?.operation ?? null"
        :schema="pluginControlSchema"
        @update:open="pluginControlOpen = $event"
      />
      <ControllerCommandModal :controller="controller" :open="commandOpen" @update:open="commandOpen = $event" @submitted="refresh" />
      <RemoteQuickViewModal :controller="controller" :open="remoteOpen" @update:open="remoteOpen = $event" />
      <MapPinningDialog
        :open="pinOpen"
        :handle="controller.pinnedObjectHandle || ''"
        :object-name="hostname"
        :machines="stations"
        :clients="controllers"
        initial-type="client"
        :initial-id="controller.id"
        :initial-associations="(controller.controlledMachines || []).map(m => m.id)"
        @update:open="pinOpen = $event"
        @pin="onPin"
        @unpin="onUnpin"
      />
    </div>
  </div>
</template>
