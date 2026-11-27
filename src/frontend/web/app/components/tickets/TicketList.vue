<script setup lang="ts">
import { assigneeName } from '~/utils/ticketAssignee'
import { ticketTitleText } from '~/utils/ticketGeneratedText'
import { useAppI18n } from '~/composables/useAppI18n'
import { formatDate, formatTime } from '~/utils/dateFormat'
import { handoverLabel } from '~/utils/escalationMatrix'
import EscalationLevelChip from '~/components/escalations/EscalationLevelChip.vue'
import { ChipGroup } from '~/components/ui/chip'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { priorityOptions } from '~/utils/levelOptions'
import { ref, computed, watch, onBeforeUnmount, onMounted } from 'vue'
import { useIncrementalList } from '~/composables/useIncrementalList'
import { useTicketPages, type TicketPageFilters } from '~/composables/useTicketPages'
import { closeBlockedByLinkedTasks } from '~/utils/taskTracking'
import { useRowWriteAccess } from '~/composables/useRowWriteAccess'
import {
  Clock,
  Cpu,
  ChevronRight,
  Search,
  Filter,
  ArrowUpDown,
  AlertTriangle,
  Package,
  SlidersHorizontal,
  Flame,
  BookmarkCheck,
  Bot,
  User,
  CalendarClock,
  Link2
} from 'lucide-vue-next'
import { Table, TableHeader, TableBody, TableRow, TableHead, TableCell } from '~/components/ui/table'
import { Badge } from '~/components/ui/badge'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import type { MaintenanceTicket, TicketStatus, PendingReason } from '~/types/maintenance'
import {
  ANDON_STYLES,
  getAndonColorForStatus,
  getAndonPriorityStyle,
  PENDING_REASON_CONFIGS,
  type AndonColorType
} from '~/utils/andonColors'

const props = withDefaults(defineProps<{
  tickets: MaintenanceTicket[]
  loading?: boolean
  fillMode?: 'outline' | 'semi-filled' | 'filled'
  /**
   * Large datasets: the rows are server pages (`GET /api/tickets/page`, 50 at a time) filtered, sorted
   * and counted by the server; `tickets` then only drives the live refresh and the group options.
   * Off: the full list is filtered and sliced here as before.
   */
  paged?: boolean
}>(), {
  fillMode: 'semi-filled',
  paged: false
})

const emit = defineEmits<{
  (e: 'selectTicket', ticket: MaintenanceTicket): void
  (e: 'updateStatus', payload: { ticketId: string; status: string }): void
  (e: 'moveStatus', ticketId: string, status: TicketStatus): void
  (e: 'setPending', payload: { ticketId: string; reason: PendingReason; details?: string }): void
  (e: 'escalateTicket', ticketId: string, reason: string): void
  (e: 'resolveEscalation', ticketId: string): void
  (e: 'reserveTicket', ticketId: string): void
}>()

// Shared tickets (no organisation) are read-only for organisation users (403 from the backend): no row actions.
const { refusal } = useRowWriteAccess()
const rowReadOnly = (ticket: MaintenanceTicket): string | null => refusal(ticket, 'ticket')

const activeStatusTab = ref<string>('all')
const activePriorityFilter = ref<string>('all')
const activeGroupFilter = ref<string>('all')
// Bound to the page's `?q=` (v-model:search) so Back and reload keep it; local when unbound.
const searchQuery = defineModel<string>('search', { default: '' })
const pendingSubFilter = ref<'All' | PendingReason>('All')
const sortMode = ref<'timeFirst' | 'priorityFirst'>('timeFirst')

/** A plain click (or Enter) on a row's ticket link opens it like the row does; a modified click keeps the browser's link behaviour. */
function openFromLink(event: MouseEvent, ticket: MaintenanceTicket) {
  if (event.ctrlKey || event.metaKey || event.shiftKey || event.button === 1) return
  event.preventDefault()
  emit('selectTicket', ticket)
}

function toggleSortMode() {
  sortMode.value = sortMode.value === 'timeFirst' ? 'priorityFirst' : 'timeFirst'
}

// Table sorting state: null = natural lifecycle order, 'asc' = ascending, 'desc' = descending
type SortDirection = 'asc' | 'desc' | null
const activeSortColumn = ref<string | null>(null)
const activeSortDirection = ref<SortDirection>(null)

// i18n: every user-visible text goes through t()
// i18n-allow: SLA, IPC, RT
const { t, tEnum } = useAppI18n()
type ColumnKey = 'ticketId' | 'machine' | 'controller' | 'prodCell' | 'lineStop' | 'department' | 'raisedAt' | 'startedAt' | 'originator' | 'worker' | 'escalation' | 'priority' | 'status' | 'sla' | 'actions'
const colLabel = (key: string) => t(`tickets.table.col.${key as ColumnKey}`)
const headLabel = (key: ColumnKey) => t(`tickets.table.head.${key}`)

// ── Column Configuration ──────────────────────────────────────────────────
export interface ColumnConfig {
  key: string
  label: string
  required?: boolean
}

const ALL_COLUMNS: ColumnConfig[] = [
  { key: 'ticketId', label: 'Ticket ID', required: true },
  { key: 'machine', label: 'Machine Name & User ID', required: true },
  { key: 'controller', label: 'Agent Host (IPC)' },
  { key: 'prodCell', label: 'Prod Cell / Line' },
  { key: 'lineStop', label: 'Line Stop' },
  { key: 'department', label: 'Department' },
  { key: 'raisedAt', label: 'Raised At' },
  { key: 'startedAt', label: 'Started At' },
  { key: 'originator', label: 'Originator' },
  { key: 'worker', label: 'Currently Working' },
  { key: 'escalation', label: 'Escalation' },
  { key: 'priority', label: 'Priority' },
  { key: 'status', label: 'Status' },
  { key: 'sla', label: 'SLA Due' },
  { key: 'actions', label: 'Action', required: true }
]

/**
 * Columns shown until the user chooses otherwise: the ones a dispatcher reads first, which fit a
 * 1440 px screen with their row actions in view. The others (agent host, production cell / line,
 * department, started at, originator, SLA due) are one click away in the column picker; the choice is remembered per browser.
 */
const DEFAULT_TICKET_COLUMNS: readonly string[] = [
  'ticketId', 'machine', 'lineStop', 'raisedAt', 'worker', 'escalation', 'priority', 'status', 'actions'
]
const COLUMNS_STORAGE_KEY = 'heimdall.tickets.columns'

function storedColumns(): Set<string> {
  try {
    const raw = typeof localStorage !== 'undefined' ? localStorage.getItem(COLUMNS_STORAGE_KEY) : null
    const stored: unknown = raw ? JSON.parse(raw) : null
    if (Array.isArray(stored)) {
      const known = new Set(ALL_COLUMNS.map(c => c.key))
      const chosen = stored.filter((key): key is string => typeof key === 'string' && known.has(key))
      // Required columns are always there, whatever was stored.
      return new Set([...ALL_COLUMNS.filter(c => c.required).map(c => c.key), ...chosen])
    }
  } catch {
    // Blocked or malformed storage: the defaults apply.
  }
  return new Set(DEFAULT_TICKET_COLUMNS)
}

// Defaults in the server render and the first client render (no hydration mismatch); the stored
// choice applies once mounted.
const visibleColumns = ref<Set<string>>(new Set(DEFAULT_TICKET_COLUMNS))
onMounted(() => { visibleColumns.value = storedColumns() })

const showColumnPicker = ref(false)

function toggleColumn(key: string) {
  const next = new Set(visibleColumns.value)
  if (next.has(key)) next.delete(key)
  else next.add(key)
  visibleColumns.value = next
  try {
    localStorage.setItem(COLUMNS_STORAGE_KEY, JSON.stringify([...next]))
  } catch {
    // The choice just does not survive a reload.
  }
}

function isColVisible(key: string): boolean {
  return visibleColumns.value.has(key)
}

// ── Status Tabs ────────────────────────────────────────────────────────────
const statusTabs = computed<{ id: string; label: string; andonType?: AndonColorType }[]>(() => [
  { id: 'all', label: t('tickets.table.tabAll') },
  { id: 'Open', label: tEnum('tickets.status', 'Open'), andonType: 'cyan' },
  { id: 'InProgress', label: tEnum('tickets.status', 'InProgress'), andonType: 'blue' },
  { id: 'Pending', label: tEnum('tickets.status', 'Pending'), andonType: 'yellow' },
  { id: 'Resolved', label: tEnum('tickets.status', 'Resolved'), andonType: 'green' },
  { id: 'Closed', label: tEnum('tickets.status', 'Closed'), andonType: 'slate' }
])

const getTabCount = (tabId: string) => {
  if (tabId === 'all') return props.tickets.length
  return props.tickets.filter(t => t.status === tabId).length
}

const getPendingCount = (reason: 'All' | PendingReason) => {
  const pendingTickets = props.tickets.filter(t => t.status === 'Pending')
  if (reason === 'All') return pendingTickets.length
  return pendingTickets.filter(t => (t.pendingReason || 'None') === reason).length
}

const getPriorityBadge = (priority: string) => {
  const andon = getAndonPriorityStyle(priority)
  return {
    class: andon.badgeClass,
    dotClass: andon.dotClass,
    label: tEnum('tickets.priority', priority).toUpperCase()
  }
}

const getStatusBadge = (status: string) => {
  const andonType = getAndonColorForStatus(status)
  const config = ANDON_STYLES[andonType]
  return {
    class: config.badgeClass,
    dotClass: config.dotClass,
    label: tEnum('tickets.status', status)
  }
}

const getRowAndonBorderClass = (tkt: MaintenanceTicket) => {
  if (tkt.isLineStop) {
    if (props.fillMode === 'filled') return 'border-l-4 border-l-rose-600 bg-rose-500/15'
    if (props.fillMode === 'semi-filled') return 'border-l-4 border-l-rose-600 bg-rose-500/[0.04]'
    return 'border-l-4 border-l-rose-600 bg-transparent'
  }
  const andonType = getAndonColorForStatus(tkt.status)
  const baseBorder = ANDON_STYLES[andonType].tableBorderClass
  if (props.fillMode === 'filled') {
    switch (andonType) {
      case 'cyan': return `${baseBorder} bg-cyan-500/10`
      case 'blue': return `${baseBorder} bg-blue-500/10`
      case 'yellow': return `${baseBorder} bg-amber-500/10`
      case 'green': return `${baseBorder} bg-emerald-500/10`
      default: return `${baseBorder} bg-slate-500/10`
    }
  } else if (props.fillMode === 'semi-filled') {
    switch (andonType) {
      case 'cyan': return `${baseBorder} bg-cyan-500/[0.03]`
      case 'blue': return `${baseBorder} bg-blue-500/[0.03]`
      case 'yellow': return `${baseBorder} bg-amber-500/[0.03]`
      case 'green': return `${baseBorder} bg-emerald-500/[0.03]`
      default: return `${baseBorder} bg-slate-500/[0.03]`
    }
  }
  return `${baseBorder} bg-transparent`
}

const formatSlaDue = (slaDueAt?: string, status?: string) => {
  if (status === 'Closed' || status === 'Resolved') return { text: t('tickets.table.completed'), overdue: false }
  if (!slaDueAt) return { text: t('tickets.table.noSla'), overdue: false }
  const span = (hours: number, mins: number) => (hours > 0 ? t('tickets.metrics.hm', { h: hours, m: mins }) : t('tickets.metrics.m', { m: mins }))
  const due = new Date(slaDueAt)
  const now = new Date()
  const diffMs = due.getTime() - now.getTime()

  if (diffMs < 0) {
    const mins = Math.abs(Math.floor(diffMs / 60000))
    const hours = Math.floor(mins / 60)
    return { text: t('tickets.table.overdueBy', { duration: span(hours, mins % 60) }), overdue: true }
  } else {
    const mins = Math.floor(diffMs / 60000)
    const hours = Math.floor(mins / 60)
    return { text: t('tickets.table.dueIn', { duration: span(hours, mins % 60) }), overdue: false }
  }
}

const priorityWeight: Record<string, number> = {
  Critical: 4,
  High: 3,
  Medium: 2,
  Low: 1
}

const lifecycleRank: Record<string, number> = {
  Open: 1,
  InProgress: 2,
  Pending: 3,
  Resolved: 4,
  Closed: 5
}

const availableGroups = computed(() => {
  const groups = new Set<string>()
  for (const t of props.tickets) {
    if (t.groupId) groups.add(t.groupId)
    if (t.machineType) groups.add(t.machineType)
  }
  return Array.from(groups)
})

const handleSort = (column: string, direction: SortDirection) => {
  activeSortColumn.value = direction ? column : null
  activeSortDirection.value = direction
}

const processedTickets = computed(() => {
  let list = [...props.tickets]

  if (activeStatusTab.value !== 'all') {
    list = list.filter(t => t.status === activeStatusTab.value)
    if (activeStatusTab.value === 'Pending' && pendingSubFilter.value !== 'All') {
      list = list.filter(t => (t.pendingReason || 'None') === pendingSubFilter.value)
    }
  }

  if (activePriorityFilter.value !== 'all') {
    list = list.filter(t => t.priority === activePriorityFilter.value)
  }

  if (activeGroupFilter.value !== 'all') {
    list = list.filter(t => t.groupId === activeGroupFilter.value || t.machineType === activeGroupFilter.value)
  }

  if (searchQuery.value.trim()) {
    const q = searchQuery.value.toLowerCase().trim()
    list = list.filter(t =>
      t.ticketNumber.toLowerCase().includes(q) ||
      t.title.toLowerCase().includes(q) ||
      ticketTitleText(t).toLowerCase().includes(q) ||
      (t.stationName && t.stationName.toLowerCase().includes(q)) ||
      (t.controllerName && t.controllerName.toLowerCase().includes(q)) ||
      (t.assignedTechnicianName && t.assignedTechnicianName.toLowerCase().includes(q)) ||
      (t.responsibleDepartment && t.responsibleDepartment.toLowerCase().includes(q)) ||
      (t.tags && t.tags.some(tag => tag.toLowerCase().includes(q)))
    )
  }

  // Sorting: explicit column sort OR dual sorting mode
  if (activeSortColumn.value && activeSortDirection.value) {
    const col = activeSortColumn.value
    const dir = activeSortDirection.value === 'asc' ? 1 : -1

    list.sort((a, b) => {
      let valA: any = ''
      let valB: any = ''

      if (col === 'title') {
        valA = a.title || ''
        valB = b.title || ''
        return dir * valA.localeCompare(valB)
      } else if (col === 'priority') {
        valA = priorityWeight[a.priority] || 0
        valB = priorityWeight[b.priority] || 0
        return dir * (valA - valB)
      } else if (col === 'status') {
        valA = a.status || ''
        valB = b.status || ''
        return dir * valA.localeCompare(valB)
      } else if (col === 'sla') {
        valA = a.slaDueAt ? new Date(a.slaDueAt).getTime() : 0
        valB = b.slaDueAt ? new Date(b.slaDueAt).getTime() : 0
        return dir * (valA - valB)
      } else if (col === 'raisedAt') {
        valA = new Date(a.createdAt).getTime()
        valB = new Date(b.createdAt).getTime()
        return dir * (valA - valB)
      }
      return 0
    })
  } else if (sortMode.value === 'priorityFirst') {
    // Priority first (Critical -> High -> Medium -> Low), then oldest open duration
    list.sort((a, b) => {
      const pA = priorityWeight[a.priority] || 0
      const pB = priorityWeight[b.priority] || 0
      if (pA !== pB) return pB - pA
      const timeA = new Date(a.createdAt).getTime()
      const timeB = new Date(b.createdAt).getTime()
      return timeA - timeB
    })
  } else {
    // Time first (follows lifecycle, then oldest open duration first)
    list.sort((a, b) => {
      const rankA = lifecycleRank[a.status] || 99
      const rankB = lifecycleRank[b.status] || 99
      if (rankA !== rankB) {
        return rankA - rankB
      }
      const timeA = new Date(a.createdAt).getTime()
      const timeB = new Date(b.createdAt).getTime()
      return timeA - timeB
    })
  }

  return list
})

// A page of rows at a time (the next one as the end of the table nears the viewport): all 229
// tickets of the enterprise dataset were ~15,000 DOM nodes and a 0.7-0.9 s render before the list
// showed. Filters and sorting still apply to the whole list; changing them starts at page one.
const loadMoreSentinel = ref<HTMLElement | null>(null)
const {
  visible: localShownTickets,
  remaining: localHiddenCount,
  showMore: localShowMore
} = useIncrementalList(processedTickets, {
  pageSize: 50,
  sentinel: loadMoreSentinel,
  resetKey: () => [activeStatusTab.value, activePriorityFilter.value, activeGroupFilter.value, searchQuery.value, pendingSubFilter.value, sortMode.value, activeSortColumn.value, activeSortDirection.value].join('|')
})

// ── Server pages (large datasets) ───────────────────────────────────────────
// The pending reason is no server filter: with it the list slices the full list as before.
const usesServer = computed(() => props.paged && !(activeStatusTab.value === 'Pending' && pendingSubFilter.value !== 'All'))
const SEARCH_DEBOUNCE_MS = 250
const serverSearch = ref(searchQuery.value)
let searchTimer: ReturnType<typeof setTimeout> | null = null
watch(searchQuery, (q) => {
  if (searchTimer) clearTimeout(searchTimer)
  searchTimer = setTimeout(() => { serverSearch.value = q }, SEARCH_DEBOUNCE_MS)
})
/** The list's sort as the server's: column sorts, else lifecycle (time first) or priority first. */
const serverSort = computed<Pick<TicketPageFilters, 'sort' | 'dir'>>(() => {
  const dir = activeSortDirection.value
  if (activeSortColumn.value && dir) {
    switch (activeSortColumn.value) {
      case 'title': return { sort: 'title', dir }
      // The server ranks Critical first ascending; the column sorts by weight (Low first ascending).
      case 'priority': return { sort: 'priority', dir: dir === 'asc' ? 'desc' : 'asc' }
      case 'sla': return { sort: 'sla', dir }
      case 'raisedAt': return { sort: 'created', dir }
      default: return { sort: 'lifecycle', dir }
    }
  }
  return sortMode.value === 'priorityFirst' ? { sort: 'priority', dir: 'asc' } : { sort: 'lifecycle', dir: 'asc' }
})
const serverPages = useTicketPages(() => ({
  status: activeStatusTab.value,
  priority: activePriorityFilter.value,
  group: activeGroupFilter.value,
  q: serverSearch.value,
  ...serverSort.value
}), { pageSize: 50, enabled: usesServer })

// Live updates arrive as changes of the full list (hub events): refetch the loaded pages once they settle.
const LIVE_REFRESH_DELAY_MS = 1000
let liveTimer: ReturnType<typeof setTimeout> | null = null
watch(() => props.tickets, () => {
  if (!usesServer.value) return
  if (liveTimer) clearTimeout(liveTimer)
  liveTimer = setTimeout(() => { liveTimer = null; void serverPages.reload() }, LIVE_REFRESH_DELAY_MS)
})
onBeforeUnmount(() => {
  if (liveTimer) clearTimeout(liveTimer)
  if (searchTimer) clearTimeout(searchTimer)
})

const shownTickets = computed(() => usesServer.value ? serverPages.items.value : localShownTickets.value)
const hiddenTicketCount = computed(() => usesServer.value ? serverPages.remaining.value : localHiddenCount.value)
const listedTicketCount = computed(() => usesServer.value ? serverPages.total.value : processedTickets.value.length)
const showMoreTickets = () => usesServer.value ? serverPages.loadMore() : localShowMore()
</script>

<template>
  <div class="space-y-4">
    <!-- Filter & Toolbar Bar -->
    <div class="flex flex-col md:flex-row md:items-center justify-between gap-4 bg-card border border-border p-4 rounded-lg">
      <div class="flex items-center gap-1.5 overflow-x-auto pb-1 md:pb-0">
        <button
          v-for="tab in statusTabs"
          :key="tab.id"
          type="button"
          @click="activeStatusTab = tab.id"
          :class="[
            'px-3 py-1.5 rounded-lg text-xs font-semibold whitespace-nowrap transition-colors flex items-center gap-2 cursor-pointer',
            activeStatusTab === tab.id
              ? 'bg-primary text-primary-foreground'
              : 'text-muted-foreground hover:bg-muted hover:text-foreground'
          ]"
        >
          <span
            v-if="tab.andonType"
            class="size-2 rounded-full shrink-0"
            :class="ANDON_STYLES[tab.andonType].dotClass"
          />
          <span>{{ tab.label }}</span>
          <span
            class="text-2xs px-1.5 py-0.2 rounded-full font-mono"
            :class="activeStatusTab === tab.id ? 'bg-primary-foreground/20 text-primary-foreground' : 'bg-muted text-muted-foreground'"
          >
            {{ getTabCount(tab.id) }}
          </span>
        </button>
      </div>

      <div class="flex flex-wrap items-center gap-2.5">
        <div class="relative w-full md:w-56">
          <Search class="absolute left-3 top-2.5 size-4 text-muted-foreground" />
          <Input
            v-model="searchQuery"
            :aria-label="t('tickets.table.search')"
            :placeholder="t('tickets.table.searchPlaceholder')"
            class="pl-9 h-9 text-xs bg-muted/30 border-border rounded-lg"
          />
        </div>

        <ChipGroup
          v-model="activePriorityFilter"
          :aria-label="t('tickets.table.priority')"
          :options="[{ value: 'all', label: t('tickets.table.tabAll') }, ...priorityOptions(['Critical', 'High', 'Medium', 'Low'], v => tEnum('tickets.priority', v))]"
          class="flex-nowrap shrink-0"
        />

        <!-- Machine Group & Line Filter -->
        <SearchableSelect
          v-if="availableGroups.length > 0"
          v-model="activeGroupFilter"
          :title="t('tickets.table.groupFilterTitle')"
          :aria-label="t('tickets.table.machineGroup')"
          class="w-48"
          :options="[{ id: 'all', label: t('tickets.table.allGroups') }, ...availableGroups.map(grp => ({ id: grp, label: grp }))]"
        />

        <!-- Dual Sorting Mode Toggle -->
        <Button
          variant="outline"
          size="sm"
          @click="toggleSortMode"
          class="h-9 px-2.5 text-xs font-medium border-border bg-card flex items-center gap-1.5"
          :title="sortMode === 'timeFirst' ? t('tickets.table.sortTimeTitle') : t('tickets.table.sortPriorityTitle')"
        >
          <ArrowUpDown class="size-3.5 text-indigo-600 dark:text-indigo-400" />
          <span class="hidden sm:inline">{{ sortMode === 'timeFirst' ? t('tickets.table.timeFirst') : t('tickets.table.priorityFirst') }}</span>
        </Button>

        <!-- Column Customizer Toggle -->
        <div class="relative">
          <Button
            variant="outline"
            size="sm"
            @click="showColumnPicker = !showColumnPicker"
            class="h-9 px-2.5 text-xs font-medium border-border bg-card flex items-center gap-1.5"
            :title="t('tickets.table.columnsTitle')"
          >
            <SlidersHorizontal class="size-3.5 text-indigo-600 dark:text-indigo-400" />
            <span class="hidden sm:inline">{{ t('tickets.table.columns') }}</span>
          </Button>

          <!-- Column Picker Dropdown -->
          <div
            v-if="showColumnPicker"
            class="absolute right-0 top-11 z-30 w-56 p-2 bg-card border border-border rounded-lg shadow-xl space-y-1 text-xs"
          >
            <div class="px-2 py-1 font-bold text-2xs uppercase text-muted-foreground border-b border-border mb-1">
              {{ t('tickets.table.toggleColumns') }}
            </div>
            <div
              v-for="col in ALL_COLUMNS"
              :key="col.key"
              class="flex items-center justify-between px-2 py-1 rounded hover:bg-muted/60 cursor-pointer"
              @click="toggleColumn(col.key)"
            >
              <span :class="isColVisible(col.key) ? 'font-semibold text-foreground' : 'text-muted-foreground'">
                {{ colLabel(col.key) }}
              </span>
              <input
                type="checkbox"
                :checked="isColVisible(col.key)"
                class="rounded border-border text-primary size-3.5"
                @click.stop="toggleColumn(col.key)"
              />
            </div>
          </div>
        </div>
      </div>
    </div>

    <!-- Pending Reason Sub-Filter (when Pending is selected) -->
    <div
      v-if="activeStatusTab === 'Pending'"
      class="flex flex-wrap items-center gap-1.5 p-3 rounded-lg bg-amber-500/10 border border-amber-500/20 text-xs"
    >
      <span class="text-2xs font-semibold text-amber-800 dark:text-amber-300 mr-2 flex items-center gap-1">
        <Filter class="size-3 text-amber-600" />
        {{ t('tickets.table.pendingFilter') }}
      </span>
      <button
        type="button"
        @click="pendingSubFilter = 'All'"
        class="px-2 py-1 rounded-lg text-xs font-semibold transition-colors cursor-pointer"
        :class="pendingSubFilter === 'All'
          ? 'bg-amber-500 text-amber-950 font-bold'
          : 'bg-background/80 text-foreground hover:bg-muted'"
      >
        {{ t('tickets.table.allCount', { count: getPendingCount('All') }) }}
      </button>
      <button
        v-for="(cfg, rKey) in PENDING_REASON_CONFIGS"
        :key="rKey"
        type="button"
        @click="pendingSubFilter = rKey"
        class="px-2 py-1 rounded-lg text-xs font-semibold transition-colors flex items-center gap-1.5 cursor-pointer"
        :class="pendingSubFilter === rKey
          ? 'bg-amber-500 text-amber-950 font-bold'
          : 'bg-background/80 text-foreground hover:bg-muted'"
      >
        <span>{{ tEnum('tickets.pendingReason', rKey) }}</span>
        <span class="text-2xs opacity-75 font-mono">({{ getPendingCount(rKey) }})</span>
      </button>
    </div>

    <!-- Tickets Table -->
    <div class="border border-border rounded-lg overflow-hidden bg-card">
      <Table>
        <TableHeader class="bg-muted/40 border-b border-border">
          <TableRow>
            <TableHead v-if="isColVisible('ticketId')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3">
              {{ headLabel('ticketId') }}
            </TableHead>
            <TableHead
              v-if="isColVisible('machine')"
              sortable
              :sort-direction="activeSortColumn === 'title' ? activeSortDirection : null"
              @sort="handleSort('title', $event)"
              class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3"
            >
              {{ headLabel('machine') }}
            </TableHead>
            <TableHead v-if="isColVisible('controller')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3">
              {{ headLabel('controller') }}
            </TableHead>
            <TableHead v-if="isColVisible('prodCell')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3">
              {{ headLabel('prodCell') }}
            </TableHead>
            <TableHead v-if="isColVisible('lineStop')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3">
              {{ headLabel('lineStop') }}
            </TableHead>
            <TableHead v-if="isColVisible('department')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3">
              {{ headLabel('department') }}
            </TableHead>
            <TableHead
              v-if="isColVisible('raisedAt')"
              sortable
              :sort-direction="activeSortColumn === 'raisedAt' ? activeSortDirection : null"
              @sort="handleSort('raisedAt', $event)"
              class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3"
            >
              {{ headLabel('raisedAt') }}
            </TableHead>
            <TableHead v-if="isColVisible('startedAt')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3">
              {{ headLabel('startedAt') }}
            </TableHead>
            <TableHead v-if="isColVisible('originator')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3">
              {{ headLabel('originator') }}
            </TableHead>
            <TableHead v-if="isColVisible('worker')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3">
              {{ headLabel('worker') }}
            </TableHead>
            <TableHead v-if="isColVisible('escalation')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3">
              {{ headLabel('escalation') }}
            </TableHead>
            <TableHead
              v-if="isColVisible('priority')"
              sortable
              :sort-direction="activeSortColumn === 'priority' ? activeSortDirection : null"
              @sort="handleSort('priority', $event)"
              class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3"
            >
              {{ headLabel('priority') }}
            </TableHead>
            <TableHead
              v-if="isColVisible('status')"
              sortable
              :sort-direction="activeSortColumn === 'status' ? activeSortDirection : null"
              @sort="handleSort('status', $event)"
              class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3"
            >
              {{ headLabel('status') }}
            </TableHead>
            <TableHead
              v-if="isColVisible('sla')"
              sortable
              :sort-direction="activeSortColumn === 'sla' ? activeSortDirection : null"
              @sort="handleSort('sla', $event)"
              class="text-xs font-semibold uppercase tracking-wide text-muted-foreground py-3 px-3"
            >
              {{ headLabel('sla') }}
            </TableHead>
            <TableHead v-if="isColVisible('actions')" class="text-xs font-semibold uppercase tracking-wide text-muted-foreground text-right py-3 px-3">
              {{ headLabel('actions') }}
            </TableHead>
          </TableRow>
        </TableHeader>

        <TableBody>
          <template v-if="listedTicketCount === 0">
            <TableRow>
              <TableCell :colspan="visibleColumns.size" class="h-32 text-center text-muted-foreground font-medium text-xs">
                {{ t('tickets.table.empty') }}
              </TableCell>
            </TableRow>
          </template>

          <template v-else>
            <TableRow
              v-for="tkt in shownTickets"
              :key="tkt.id"
              v-ctx:ticket="tkt"
              class="border-b border-border hover:bg-muted/50 transition-colors group cursor-pointer"
              :class="getRowAndonBorderClass(tkt)"
              @click="emit('selectTicket', tkt)"
            >
              <!-- Ticket ID -->
              <TableCell v-if="isColVisible('ticketId')" class="py-3 px-3">
                <!-- The row's keyboard entry: a real link (new tab with Ctrl / middle click), opened in place otherwise -->
                <a
                  :href="`/dashboard/tickets/${encodeURIComponent(tkt.id)}`"
                  class="text-xs font-mono font-bold text-indigo-600 dark:text-indigo-400 whitespace-nowrap rounded hover:underline focus-visible:outline-2 focus-visible:outline-ring"
                  :aria-label="t('tickets.list.openRowLabel', { number: tkt.ticketNumber, title: ticketTitleText(tkt) })"
                  data-testid="ticket-row-link"
                  @click.stop="openFromLink($event, tkt)"
                >
                  {{ tkt.ticketNumber }}
                </a>
              </TableCell>

              <!-- Machine & Operator -->
              <TableCell v-if="isColVisible('machine')" class="py-3 px-3">
                <div class="flex items-start gap-2.5">
                  <Cpu class="size-3.5 shrink-0 text-muted-foreground" />
                  <div>
                    <div class="flex items-center gap-1.5">
                      <span class="text-xs font-bold text-foreground">{{ tkt.stationName || tkt.stationId || t('tickets.personal.station') }}</span>
                      <span v-if="tkt.externalOperatorName || tkt.externalOperatorId" class="text-2xs font-mono text-muted-foreground">
                        ({{ tkt.externalOperatorName || tkt.externalOperatorId }})
                      </span>
                    </div>
                    <div class="text-xs text-foreground font-medium line-clamp-1 group-hover:text-indigo-600 dark:group-hover:text-indigo-400 transition-colors">
                      {{ ticketTitleText(tkt) }}
                    </div>
                  </div>
                </div>
              </TableCell>

              <!-- Agent Host (IPC) -->
              <TableCell v-if="isColVisible('controller')" class="py-3 px-3 text-xs font-mono text-muted-foreground">
                {{ tkt.controllerName || tkt.controllerId || t('tickets.table.direct') }}
              </TableCell>

              <!-- Prod Cell / Line -->
              <TableCell v-if="isColVisible('prodCell')" class="py-3 px-3 text-xs text-foreground font-medium">
                {{ tkt.groupId || tkt.stationName || t('tickets.table.defaultLine') }}
              </TableCell>

              <!-- Line Stop -->
              <TableCell v-if="isColVisible('lineStop')" class="py-3 px-3">
                <Badge
                  v-if="tkt.isLineStop"
                  variant="outline"
                  class="bg-rose-600 text-white text-2xs font-semibold border-transparent flex items-center gap-1"
                >
                  <Flame class="size-2.5" />
                  <span>{{ t('tickets.table.stop') }} {{ tkt.lineStopDurationMinutes ? `(${t('tickets.metrics.m', { m: tkt.lineStopDurationMinutes })})` : '' }}</span>
                </Badge>
                <span v-else class="text-2xs text-muted-foreground">{{ t('tickets.table.no') }}</span>
              </TableCell>

              <!-- Responsible Department -->
              <TableCell v-if="isColVisible('department')" class="py-3 px-3">
                <span v-if="tkt.responsibleDepartment" class="text-2xs font-semibold text-indigo-600 dark:text-indigo-400 bg-indigo-500/10 px-2 py-0.5 rounded-md">
                  {{ tkt.responsibleDepartment }}
                </span>
                <span v-else class="text-2xs text-muted-foreground">-</span>
              </TableCell>

              <!-- Raised At -->
              <TableCell v-if="isColVisible('raisedAt')" class="py-3 px-3 text-xs font-mono text-muted-foreground whitespace-nowrap">
                {{ formatDate(tkt.createdAt) }}
                {{ formatTime(tkt.createdAt) }}
              </TableCell>

              <!-- Started At -->
              <TableCell v-if="isColVisible('startedAt')" class="py-3 px-3 text-xs font-mono text-muted-foreground whitespace-nowrap">
                <span v-if="tkt.startedAt || tkt.qrScannedAt" class="text-blue-600 dark:text-blue-400 font-medium">
                  {{ formatTime(tkt.startedAt || tkt.qrScannedAt!) }}
                  <span v-if="tkt.reactionTimeMinutes !== undefined" class="text-2xs text-muted-foreground ml-1">
                    {{ t('tickets.table.reactionTime', { minutes: tkt.reactionTimeMinutes }) }}
                  </span>
                </span>
                <span v-else class="text-muted-foreground">-</span>
              </TableCell>

              <!-- Originator -->
              <TableCell v-if="isColVisible('originator')" class="py-3 px-3">
                <div class="flex items-center gap-1 text-2xs font-medium">
                  <Bot v-if="tkt.originatorType === 'MachineAutomatic'" class="size-3 text-cyan-600" />
                  <CalendarClock v-else-if="tkt.originatorType === 'ScheduledMaintenance'" class="size-3 text-emerald-600" />
                  <User v-else class="size-3 text-indigo-600" />
                  <span class="truncate max-w-[90px]">
                    {{ tEnum('tickets.originator', tkt.originatorType || 'ManualUser') }}
                  </span>
                </div>
              </TableCell>

              <!-- Working Tech / Reserved -->
              <TableCell v-if="isColVisible('worker')" class="py-3 px-3 text-xs">
                <div class="flex items-center gap-1.5">
                  <div class="w-5 h-5 rounded-full bg-muted text-foreground flex items-center justify-center text-2xs font-bold shrink-0">
                    {{ (assigneeName(tkt.assignedTechnicianName) || tkt.reservedBy || '?').charAt(0) }}
                  </div>
                  <div class="truncate max-w-[100px]">
                    <span class="text-foreground font-medium text-xs block truncate">
                      {{ assigneeName(tkt.assignedTechnicianName) || tkt.reservedBy || t('tickets.table.unassigned') }}
                    </span>
                    <span v-if="tkt.reservedBy && !assigneeName(tkt.assignedTechnicianName)" class="text-2xs text-amber-600 dark:text-amber-400 font-bold block">
                      {{ t('tickets.table.reserved') }}
                    </span>
                  </div>
                </div>
              </TableCell>

              <!-- Escalation -->
              <TableCell v-if="isColVisible('escalation')" class="py-3 px-3">
                <Badge
                  v-if="tkt.isEscalated"
                  variant="outline"
                  class="text-2xs bg-rose-500/15 text-rose-700 dark:text-rose-300 border-rose-500/30 font-semibold px-1.5 py-0 flex items-center gap-1"
                >
                  <AlertTriangle class="size-2.5" />
                  <EscalationLevelChip
                    data-testid="list-escalation-level"
                    :level="tkt.escalationLevel"
                    :is-escalated="tkt.isEscalated"
                    :acknowledged="tkt.escalationAcknowledged"
                    :acknowledged-by="tkt.escalationAcknowledgedBy"
                    :acknowledged-at="tkt.escalationAcknowledgedAt"
                  />
                  <span>{{ t('tickets.table.escalated') }}{{ tkt.escalationHandoverState ? ` · ${handoverLabel(tkt.escalationHandoverState)}` : '' }}</span>
                </Badge>
                <span v-else class="text-2xs text-muted-foreground">-</span>
              </TableCell>

              <!-- Priority -->
              <TableCell v-if="isColVisible('priority')" class="py-3 px-3">
                <Badge variant="outline" :class="getPriorityBadge(tkt.priority).class" class="text-2xs font-medium px-2 py-0.5 rounded-md inline-flex items-center gap-1.5">
                  <span class="size-1.5 rounded-full shrink-0" :class="getPriorityBadge(tkt.priority).dotClass" />
                  <span>{{ getPriorityBadge(tkt.priority).label }}</span>
                </Badge>
              </TableCell>

              <!-- Status -->
              <TableCell v-if="isColVisible('status')" class="py-3 px-3">
                <div class="flex flex-col gap-1 items-start">
                  <div
                    class="inline-flex items-center gap-1.5 px-2 py-0.5 rounded-md border text-2xs font-semibold"
                    :class="getStatusBadge(tkt.status).class"
                  >
                    <span class="size-1.5 rounded-full shrink-0" :class="getStatusBadge(tkt.status).dotClass" />
                    <span>{{ getStatusBadge(tkt.status).label }}</span>
                  </div>

                  <!-- Pending reason chip if Pending -->
                  <div
                    v-if="tkt.status === 'Pending'"
                    class="inline-flex items-center gap-1 text-2xs font-medium px-1.5 py-0.2 rounded border"
                    :class="PENDING_REASON_CONFIGS[tkt.pendingReason || 'None']?.badgeClass"
                  >
                    <Package class="size-2.5 shrink-0" />
                    <span>{{ tEnum('tickets.pendingReason', tkt.pendingReason || 'None') }}</span>
                  </div>
                </div>
              </TableCell>

              <!-- SLA Due -->
              <TableCell v-if="isColVisible('sla')" class="py-3 px-3">
                <div class="flex items-center gap-1 font-mono text-2xs" :class="formatSlaDue(tkt.slaDueAt, tkt.status).overdue ? 'text-rose-600 dark:text-rose-400 font-medium' : 'text-muted-foreground'">
                  <Clock class="size-3" />
                  <span>{{ formatSlaDue(tkt.slaDueAt, tkt.status).text }}</span>
                </div>
              </TableCell>

              <!-- Actions -->
              <TableCell v-if="isColVisible('actions')" class="text-right py-3 px-3">
                <div v-if="!rowReadOnly(tkt)" class="flex items-center justify-end gap-1.5" @click.stop>
                  <!-- Reservation Button for Technicians on Open Tickets -->
                  <Button
                    v-if="tkt.status === 'Open' && !tkt.reservedBy"
                    size="sm"
                    variant="outline"
                    class="h-7 px-2 text-2xs font-bold text-amber-700 dark:text-amber-300 border-amber-500/30 hover:bg-amber-500/10 cursor-pointer"
                    @click="emit('reserveTicket', tkt.id)"
                    :title="t('tickets.table.reserveTitle')"
                  >
                    <BookmarkCheck class="size-3 mr-0.5" />
                    {{ t('tickets.table.reserve') }}
                  </Button>

                  <Button
                    v-if="tkt.status === 'Open'"
                    size="sm"
                    variant="outline"
                    class="h-7 px-2 text-2xs font-semibold text-indigo-600 dark:text-indigo-400 border-indigo-500/30 hover:bg-indigo-500/10 cursor-pointer"
                    @click="emit('moveStatus', tkt.id, 'InProgress')"
                    :title="t('tickets.table.startTitle')"
                  >
                    {{ t('tickets.table.start') }}
                  </Button>
                  <Button
                    v-else-if="tkt.status === 'InProgress'"
                    size="sm"
                    variant="outline"
                    class="h-7 px-2 text-2xs font-semibold text-emerald-600 dark:text-emerald-400 border-emerald-500/30 hover:bg-emerald-500/10 cursor-pointer"
                    @click="emit('moveStatus', tkt.id, 'Resolved')"
                    :title="t('tickets.table.resolveTitle')"
                  >
                    {{ t('tickets.table.resolve') }}
                  </Button>
                  <Button
                    v-else-if="tkt.status === 'Pending'"
                    size="sm"
                    variant="outline"
                    class="h-7 px-2 text-2xs font-semibold text-blue-600 dark:text-blue-400 border-blue-500/30 hover:bg-blue-500/10 cursor-pointer"
                    @click="emit('moveStatus', tkt.id, 'InProgress')"
                    :title="t('tickets.table.resumeTitle')"
                  >
                    {{ t('tickets.table.resume') }}
                  </Button>
                  <!-- Linked tasks still open: Close is refused here with the reason (the backend's 409 stays the fallback) -->
                  <span
                    v-else-if="tkt.status === 'Resolved' && closeBlockedByLinkedTasks(tkt)"
                    class="inline-flex items-center gap-1.5"
                    :title="t('tickets.table.cannotClose', { reason: closeBlockedByLinkedTasks(tkt) })"
                    data-testid="ticket-list-close-blocked"
                  >
                    <span class="inline-flex items-center gap-1 text-2xs font-semibold text-amber-700 dark:text-amber-300">
                      <Link2 class="size-3 shrink-0" />
                      {{ closeBlockedByLinkedTasks(tkt) }}
                    </span>
                    <Button
                      size="sm"
                      variant="outline"
                      class="h-7 px-2 text-2xs font-semibold text-muted-foreground border-border"
                      disabled
                    >
                      {{ t('tickets.table.close') }}
                    </Button>
                  </span>
                  <Button
                    v-else-if="tkt.status === 'Resolved'"
                    size="sm"
                    variant="outline"
                    class="h-7 px-2 text-2xs font-semibold text-muted-foreground border-border hover:bg-muted cursor-pointer"
                    @click="emit('moveStatus', tkt.id, 'Closed')"
                    :title="t('tickets.table.closeTitle')"
                  >
                    {{ t('tickets.table.close') }}
                  </Button>
                  <Button
                    v-else-if="tkt.status === 'Closed'"
                    size="sm"
                    variant="outline"
                    class="h-7 px-2 text-2xs font-semibold text-cyan-600 dark:text-cyan-400 border-cyan-500/30 hover:bg-cyan-500/10 cursor-pointer"
                    @click="emit('moveStatus', tkt.id, 'Open')"
                    :title="t('tickets.table.reopenTitle')"
                  >
                    {{ t('tickets.table.reopen') }}
                  </Button>

                  <Button
                    variant="ghost"
                    size="sm"
                    class="size-7 p-0 text-muted-foreground hover:text-foreground hover:bg-muted rounded-lg cursor-pointer"
                    @click.stop="emit('selectTicket', tkt)"
                    :aria-label="t('tickets.table.openTicket', { number: tkt.ticketNumber })"
                    :title="t('tickets.table.viewTitle')"
                  >
                    <ChevronRight class="size-4" />
                  </Button>
                </div>
              </TableCell>
            </TableRow>
          </template>
        </TableBody>
      </Table>
      <div
        v-if="hiddenTicketCount > 0"
        ref="loadMoreSentinel"
        class="flex items-center justify-center gap-3 border-t border-border py-3 text-xs text-muted-foreground"
        data-testid="ticket-list-more"
      >
        <span>{{ t('tickets.table.showing', { shown: shownTickets.length, total: listedTicketCount }) }}</span>
        <Button size="sm" variant="outline" class="h-7 px-3 text-xs cursor-pointer" @click="showMoreTickets">
          {{ t('tickets.table.showMore', { count: Math.min(50, hiddenTicketCount) }) }}
        </Button>
      </div>
    </div>
  </div>
</template>
