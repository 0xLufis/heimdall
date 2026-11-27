<script setup lang="ts">
import { assigneeName } from '~/utils/ticketAssignee'
import { ticketTitleText } from '~/utils/ticketGeneratedText'
import { useAppI18n } from '~/composables/useAppI18n'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useTicketPages } from '~/composables/useTicketPages'
import type { MaintenanceTicket, TicketStatus, PendingReason } from '~/types/maintenance'
import { setDragImageAtClickPoint } from '~/utils/reorderList'
import { closeBlockedByLinkedTasks } from '~/utils/taskTracking'
import { useRowWriteAccess } from '~/composables/useRowWriteAccess'
import { ticketMatchesText } from '~/utils/deepLinkQueries'
import { ticketSlaCountdown } from '~/utils/ticketSla'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import { Input } from '~/components/ui/input'
import { Badge } from '~/components/ui/badge'
import { Button } from '~/components/ui/button'
import {
  Clock,
  ArrowRight,
  Layers,
  ChevronDown,
  SlidersHorizontal,
  AlertTriangle,
  X,
  Package,
  Link2,
  Search,
  CalendarClock
} from 'lucide-vue-next'
import TicketEscalateDialog from '~/components/escalations/TicketEscalateDialog.vue'
import EscalationLevelChip from '~/components/escalations/EscalationLevelChip.vue'
import { localizedStoredTargetLabel, type TicketEscalationState } from '~/utils/escalationMatrix'
import {
  ANDON_STYLES,
  getAndonColorForStatus,
  getAndonPriorityStyle,
  PENDING_REASON_CONFIGS,
  type AndonColorType
} from '~/utils/andonColors'

const props = withDefaults(defineProps<{
  tickets: MaintenanceTicket[]
  fillMode?: 'outline' | 'semi-filled' | 'filled'
  /**
   * Large datasets: each column reads its own server pages (`status=<column>`, 25 at a time) and the
   * headers show the server's counts per status; `tickets` then only drives the pending-reason counts
   * and the live refresh. Off: the columns slice `tickets` as before.
   */
  paged?: boolean
}>(), {
  fillMode: 'semi-filled',
  paged: false
})

const emit = defineEmits<{
  (e: 'selectTicket', ticket: MaintenanceTicket): void
  (e: 'moveStatus', ticketId: string, status: TicketStatus): void
  (e: 'setPending', payload: { ticketId: string; reason: PendingReason; details?: string }): void
  (e: 'escalateTicket', ticketId: string, reason: string): void
  (e: 'resolveEscalation', ticketId: string): void
  /** A move to Closed the board refused itself (linked tasks still open); `message` says why, for the page's toast. */
  (e: 'closeRefused', ticketId: string, message: string): void
}>()

// i18n: every user-visible text goes through t()
// i18n-allow: SLA
const { t, tEnum } = useAppI18n()

// ── Strictly 5 Canonical Columns ─────────────────────────────────────────────
const columns: {
  id: TicketStatus
  label: string
  andonType: AndonColorType
  nextStatus?: TicketStatus
  nextLabel?: string
}[] = [
  {
    id: 'Open',
    get label() { return tEnum('tickets.status', 'Open') },
    andonType: 'cyan',
    nextStatus: 'InProgress',
    get nextLabel() { return t('tickets.kanban.next.Open') }
  },
  {
    id: 'InProgress',
    get label() { return tEnum('tickets.status', 'InProgress') },
    andonType: 'blue',
    nextStatus: 'Resolved',
    get nextLabel() { return t('tickets.kanban.next.InProgress') }
  },
  {
    id: 'Pending',
    get label() { return tEnum('tickets.status', 'Pending') },
    andonType: 'yellow',
    nextStatus: 'InProgress',
    get nextLabel() { return t('tickets.kanban.next.Pending') }
  },
  {
    id: 'Resolved',
    get label() { return tEnum('tickets.status', 'Resolved') },
    andonType: 'green',
    nextStatus: 'Closed',
    get nextLabel() { return t('tickets.kanban.next.Resolved') }
  },
  {
    id: 'Closed',
    get label() { return tEnum('tickets.status', 'Closed') },
    andonType: 'slate',
    nextStatus: 'Open',
    get nextLabel() { return t('tickets.kanban.next.Closed') }
  }
]

// ── Text search ──────────────────────────────────────────────────────────────
// Bound to the page's `?q=` (v-model:search): number, title, station, assignee, error code and tags.
const search = defineModel<string>('search', { default: '' })
const SEARCH_DEBOUNCE_MS = 250
const serverSearch = ref(search.value)
let searchTimer: ReturnType<typeof setTimeout> | null = null
watch(search, (q) => {
  if (searchTimer) clearTimeout(searchTimer)
  searchTimer = setTimeout(() => { serverSearch.value = q }, SEARCH_DEBOUNCE_MS)
})
const searchedTickets = computed(() =>
  search.value.trim() ? props.tickets.filter(t => ticketMatchesText(t, search.value)) : props.tickets)

// The SLA countdown on the cards follows the clock (a minute is its resolution).
const now = ref(Date.now())
let clockTimer: ReturnType<typeof setInterval> | null = null
onMounted(() => { clockTimer = setInterval(() => { now.value = Date.now() }, 60_000) })
const slaOf = (ticket: MaintenanceTicket) => ticketSlaCountdown(ticket, now.value)

// ── State ────────────────────────────────────────────────────────────────────
const draggedTicketId = ref<string | null>(null)
const dragOverColumn = ref<string | null>(null)
const pendingSubFilter = ref<'All' | PendingReason>('All')

// Modal state for editing PendingReason
const activePendingTicket = ref<MaintenanceTicket | null>(null)
const pendingDraftReason = ref<PendingReason>('Parts')
const pendingDraftDetails = ref<string>('')

// Modal state for Quick Escalation
const activeEscalateTicket = ref<MaintenanceTicket | null>(null)
const escalateDraftReason = ref<string>('')

// ── Filtering ────────────────────────────────────────────────────────────────
const getTicketsByColumn = (colId: TicketStatus) => {
  return searchedTickets.value.filter((t) => {
    if (t.status !== colId) return false
    if (colId === 'Pending' && pendingSubFilter.value !== 'All') {
      return (t.pendingReason || 'None') === pendingSubFilter.value
    }
    return true
  })
}

// Each column's tickets, filtered once per change instead of three times per render, and shown a
// page at a time: every card of every column (229 tickets on the enterprise dataset) made opening
// the board a 0.7-0.8 s render. Dropping onto a column works whatever it shows.
const columnTickets = computed(() => {
  const byColumn = {} as Record<TicketStatus, MaintenanceTicket[]>
  for (const col of columns) byColumn[col.id] = getTicketsByColumn(col.id)
  return byColumn
})
const KANBAN_COLUMN_PAGE = 25
const columnPages = ref<Partial<Record<TicketStatus, number>>>({})
const shownInColumn = (colId: TicketStatus) =>
  (columnTickets.value[colId] ?? []).slice(0, (columnPages.value[colId] ?? 1) * KANBAN_COLUMN_PAGE)
const showMoreInColumn = (colId: TicketStatus) => {
  columnPages.value = { ...columnPages.value, [colId]: (columnPages.value[colId] ?? 1) + 1 }
}

// Server pages per column (only requested while `paged`).
const serverColumns = Object.fromEntries(columns.map(col => [col.id, useTicketPages(
  () => ({ status: col.id, q: serverSearch.value.trim() || undefined }),
  { pageSize: KANBAN_COLUMN_PAGE, enabled: () => props.paged }
)])) as Record<TicketStatus, ReturnType<typeof useTicketPages>>
// The Pending sub-filter (reason) is not a server filter: that column slices the full list then.
const usesServer = (colId: TicketStatus) => props.paged && !(colId === 'Pending' && pendingSubFilter.value !== 'All')
const columnCount = (colId: TicketStatus) => usesServer(colId)
  ? (serverColumns[colId].countsByStatus.value[colId] ?? serverColumns[colId].total.value)
  : (columnTickets.value[colId] ?? []).length
const columnShown = (colId: TicketStatus) => usesServer(colId) ? serverColumns[colId].items.value : shownInColumn(colId)
const columnRemaining = (colId: TicketStatus) => usesServer(colId)
  ? serverColumns[colId].remaining.value
  : (columnTickets.value[colId] ?? []).length - shownInColumn(colId).length
const columnShowMore = (colId: TicketStatus) => usesServer(colId) ? serverColumns[colId].loadMore() : showMoreInColumn(colId)

// Live updates arrive as changes of the full list (hub events): the columns refetch their loaded
// pages once the changes settle.
const LIVE_REFRESH_DELAY_MS = 1000
let liveTimer: ReturnType<typeof setTimeout> | null = null
watch(() => props.tickets, () => {
  if (!props.paged) return
  if (liveTimer) clearTimeout(liveTimer)
  liveTimer = setTimeout(() => {
    liveTimer = null
    for (const col of columns) void serverColumns[col.id].reload()
  }, LIVE_REFRESH_DELAY_MS)
})
onBeforeUnmount(() => {
  if (liveTimer) clearTimeout(liveTimer)
  if (searchTimer) clearTimeout(searchTimer)
  if (clockTimer) clearInterval(clockTimer)
})

const getPendingCountByReason = (reason: PendingReason | 'All') => {
  const pendingTickets = props.tickets.filter(t => t.status === 'Pending')
  if (reason === 'All') return pendingTickets.length
  return pendingTickets.filter(t => (t.pendingReason || 'None') === reason).length
}

// ── Closure gate ────────────────────────────────────────────────────────────
// A ticket whose linked tasks still block closure (backend `blockingTaskCount`) cannot go to Closed: the board says
// why instead of sending the change and showing the backend's 409 (which stays the fallback for unknown counts).
const findTicket = (ticketId: string): MaintenanceTicket | undefined =>
  props.tickets.find(t => t.id === ticketId)
  ?? (props.paged ? columns.map(col => serverColumns[col.id].items.value.find(t => t.id === ticketId)).find(Boolean) : undefined)

const closeBlockReason = (ticketId: string | null, target: TicketStatus | string): string | null => {
  if (target !== 'Closed' || !ticketId) return null
  const ticket = findTicket(ticketId)
  return ticket ? closeBlockedByLinkedTasks(ticket) : null
}

/** A card's own check (no lookup): the reason its quick Close is refused. */
const quickCloseBlock = (ticket: MaintenanceTicket, next: TicketStatus) => next === 'Closed' ? closeBlockedByLinkedTasks(ticket) : null

/** Reason shown on the Closed column while a ticket that cannot close is dragged over it. */
const dragBlockedReason = computed(() =>
  dragOverColumn.value === 'Closed' ? closeBlockReason(draggedTicketId.value, 'Closed') : null)

function refuseClose(ticketId: string, reason: string) {
  const number = findTicket(ticketId)?.ticketNumber
  emit('closeRefused', ticketId, number ? t('tickets.kanban.cannotCloseNumber', { number, reason }) : t('tickets.kanban.cannotCloseTicket', { reason }))
}

// Shared tickets (no organisation) are read-only for organisation users (the backend answers 403): such a card is
// not draggable and offers no quick actions; its tooltip says why.
const { refusal } = useRowWriteAccess()
const cardReadOnly = (ticket: MaintenanceTicket): string | null => refusal(ticket, 'ticket')

// ── Drag & Drop ─────────────────────────────────────────────────────────────
function onDragStart(event: DragEvent, ticketId: string) {
  setDragImageAtClickPoint(event)
  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
    event.dataTransfer.setData('text/plain', ticketId)
  }
  draggedTicketId.value = ticketId
}

function onDragOver(event: DragEvent, colId: string) {
  event.preventDefault()
  if (event.dataTransfer) {
    event.dataTransfer.dropEffect = closeBlockReason(draggedTicketId.value, colId) ? 'none' : 'move'
  }
  dragOverColumn.value = colId
}

function onDragLeave(colId: string) {
  if (dragOverColumn.value === colId) {
    dragOverColumn.value = null
  }
}

function onDrop(event: DragEvent, targetColId: TicketStatus) {
  event.preventDefault()
  const ticketId = event.dataTransfer?.getData('text/plain') || draggedTicketId.value
  draggedTicketId.value = null
  dragOverColumn.value = null

  if (!ticketId) return
  const blocked = closeBlockReason(ticketId, targetColId)
  if (blocked) {
    refuseClose(ticketId, blocked)
    return
  }
  const ticket = props.tickets.find(t => t.id === ticketId)
  if (!ticket || cardReadOnly(ticket)) return

  if (targetColId === 'Pending') {
    openPendingSelector(event, ticket)
  } else {
    emit('moveStatus', ticketId, targetColId)
  }
}

function onQuickMove(event: Event, ticketId: string, nextStatus: TicketStatus) {
  event.stopPropagation()
  const blocked = closeBlockReason(ticketId, nextStatus)
  if (blocked) {
    refuseClose(ticketId, blocked)
    return
  }
  if (nextStatus === 'Pending') {
    const ticket = props.tickets.find(t => t.id === ticketId)
    if (ticket) {
      openPendingSelector(event, ticket)
      return
    }
  }
  emit('moveStatus', ticketId, nextStatus)
}

// ── Pending Modal Handlers ───────────────────────────────────────────────────
function openPendingSelector(event: Event, ticket: MaintenanceTicket) {
  event.stopPropagation()
  activePendingTicket.value = ticket
  pendingDraftReason.value = ticket.pendingReason || 'Parts'
  pendingDraftDetails.value = ticket.pendingDetails || ''
}

function applyPendingReason() {
  if (!activePendingTicket.value) return
  const t = activePendingTicket.value
  const newReason = pendingDraftReason.value
  const newDetails = pendingDraftDetails.value

  t.status = 'Pending'
  t.pendingReason = newReason
  t.pendingDetails = newDetails

  emit('setPending', {
    ticketId: t.id,
    reason: newReason,
    details: newDetails
  })
  emit('moveStatus', t.id, 'Pending')
  activePendingTicket.value = null
}

function closePendingSelector() {
  activePendingTicket.value = null
}

// ── Quick Escalation Handlers ────────────────────────────────────────────────
function openEscalateModal(event: Event, ticket: MaintenanceTicket) {
  event.stopPropagation()
  activeEscalateTicket.value = ticket
  escalateDraftReason.value = ''
}

function handleEscalated(state: TicketEscalationState) {
  if (activeEscalateTicket.value) {
    activeEscalateTicket.value.isEscalated = true
    activeEscalateTicket.value.escalationLevel = state.level
    activeEscalateTicket.value.escalationReason = state.reason ?? null
    activeEscalateTicket.value.escalationTarget = state.target ?? null
    activeEscalateTicket.value.escalationHandoverState = state.handover as MaintenanceTicket['escalationHandoverState']
    emit('escalateTicket', state.ticketId, state.reason || '')
  }
  activeEscalateTicket.value = null
}

// ── De-escalation (confirmed) ────────────────────────────────────────────────
// Ending an escalation stops the escalation ladder for the ticket: it asks first, it never happens on a stray click.
const deescalateTicket = ref<MaintenanceTicket | null>(null)

function askDeescalate(event: Event, ticket: MaintenanceTicket) {
  event.stopPropagation()
  deescalateTicket.value = ticket
}

function confirmDeescalate() {
  const ticket = deescalateTicket.value
  deescalateTicket.value = null
  if (!ticket) return
  emit('resolveEscalation', ticket.id)
}
</script>

<template>
  <div class="space-y-4">
    <div class="flex items-center gap-2">
      <div class="relative w-full sm:w-72">
        <Search class="absolute left-3 top-2.5 size-4 text-muted-foreground" aria-hidden="true" />
        <Input
          v-model="search"
          :aria-label="t('tickets.kanban.search')"
          :placeholder="t('tickets.kanban.searchPlaceholder')"
          class="pl-9 h-9 text-xs bg-muted/30 border-border rounded-lg"
          data-testid="kanban-search"
        />
      </div>
    </div>

    <!-- Horizontal scrolling container for 5 Canonical Columns -->
    <div class="flex gap-4 overflow-x-auto pb-4 items-start min-h-[600px] custom-scrollbar">
      <div
        v-for="col in columns"
        :key="col.id"
        @dragover="onDragOver($event, col.id)"
        @dragleave="onDragLeave(col.id)"
        @drop="onDrop($event, col.id)"
        class="w-[330px] shrink-0 bg-card border rounded-lg p-3.5 flex flex-col gap-3 min-h-[540px] transition-colors duration-200"
        :class="[
          dragOverColumn === col.id && col.id === 'Closed' && dragBlockedReason
            ? 'border-rose-500/60 ring-2 ring-rose-500/30'
            : dragOverColumn === col.id
              ? `${ANDON_STYLES[col.andonType].borderClass} ring-2 ring-primary/20`
              : 'border-border'
        ]"
      >
        <!-- Column Header -->
        <div class="pb-3 border-b border-border px-1">
          <div class="flex items-center justify-between">
            <div class="flex items-center gap-2">
              <span class="size-2.5 rounded-full shrink-0" :class="ANDON_STYLES[col.andonType].dotClass" />
              <span class="text-xs font-semibold text-foreground">{{ col.label }}</span>
            </div>

            <!-- Total Column Count -->
            <span
              class="px-2.5 py-0.5 rounded-full text-xs font-semibold font-mono border"
              :class="ANDON_STYLES[col.andonType].badgeClass"
            >
              {{ columnCount(col.id) }}
            </span>
          </div>

          <!-- A dragged ticket whose linked tasks are still open cannot be dropped here -->
          <p
            v-if="col.id === 'Closed' && dragBlockedReason"
            class="mt-2 flex items-center gap-1.5 rounded-md border border-rose-500/30 bg-rose-500/10 px-2 py-1 text-xs font-semibold text-rose-700 dark:text-rose-300"
            data-testid="kanban-close-blocked"
          >
            <Link2 class="size-3 shrink-0" />
            {{ t('tickets.kanban.cannotClose', { reason: dragBlockedReason }) }}
          </p>

          <!-- Pending Reason Sub-Filter Tabs -->
          <div v-if="col.id === 'Pending'" class="mt-2.5 pt-2 border-t border-border/60">
            <div class="flex items-center justify-between mb-1.5">
              <span class="text-xs font-medium text-muted-foreground flex items-center gap-1">
                <SlidersHorizontal class="w-2.5 h-2.5 text-amber-500" />
                {{ t('tickets.kanban.filterReason') }}
              </span>
              <span class="text-xs font-mono font-bold text-amber-700 dark:text-amber-300">
                {{ t('tickets.kanban.total', { count: getPendingCountByReason('All') }) }}
              </span>
            </div>

            <div class="flex flex-wrap gap-1">
              <button
                type="button"
                @click="pendingSubFilter = 'All'"
                class="px-1.5 py-0.5 rounded-md text-xs font-bold transition-colors"
                :class="pendingSubFilter === 'All'
                  ? 'bg-amber-500 text-amber-950 font-semibold'
                  : 'bg-muted/80 text-muted-foreground hover:text-foreground'"
              >
                {{ t('tickets.kanban.all') }}
              </button>
              <button
                v-for="(cfg, rKey) in PENDING_REASON_CONFIGS"
                :key="rKey"
                type="button"
                @click="pendingSubFilter = rKey"
                class="px-1.5 py-0.5 rounded-md text-xs font-semibold transition-colors flex items-center gap-1"
                :class="pendingSubFilter === rKey
                  ? 'bg-amber-500 text-amber-950 font-semibold'
                  : 'bg-muted/80 text-muted-foreground hover:text-foreground'"
              >
                <span>{{ tEnum('tickets.pendingReason', rKey) }}</span>
                <span class="text-xs opacity-75 font-mono">({{ getPendingCountByReason(rKey) }})</span>
              </button>
            </div>
          </div>
        </div>

        <!-- Tickets List in Column -->
        <div class="space-y-3 flex-1 overflow-y-auto pr-1">
          <!-- Empty State -->
          <div
            v-if="columnCount(col.id) === 0"
            class="h-32 flex flex-col items-center justify-center gap-1 text-xs font-medium text-muted-foreground border border-dashed border-border rounded-lg bg-muted/20"
          >
            <span class="size-2 rounded-full opacity-40" :class="ANDON_STYLES[col.andonType].dotClass" />
            <span>{{ t('tickets.kanban.empty') }}</span>
          </div>

          <!-- Card -->
          <div
            v-for="ticket in columnShown(col.id)"
            :key="ticket.id"
            v-ctx:ticket="ticket"
            :draggable="cardReadOnly(ticket) ? 'false' : 'true'"
            :title="cardReadOnly(ticket) ?? undefined"
            tabindex="0"
            :aria-label="`${ticket.ticketNumber}: ${ticketTitleText(ticket)}`"
            data-testid="kanban-card"
            @dragstart="onDragStart($event, ticket.id)"
            @dragend="draggedTicketId = null"
            @click="emit('selectTicket', ticket)"
            @keydown.enter.self.prevent="emit('selectTicket', ticket)"
            class="relative rounded-lg border transition-colors duration-200 cursor-grab active:cursor-grabbing group flex flex-col justify-between gap-3 select-none overflow-hidden"
            :class="[
              ticket.isEscalated ? 'border-rose-500/80 ring-2 ring-rose-500/40 bg-rose-500/[0.03]' : ANDON_STYLES[getAndonColorForStatus(ticket.status)].borderClass,
              props.fillMode === 'filled'
                ? 'bg-muted/80 dark:bg-muted/50 border-primary/30'
                : props.fillMode === 'outline'
                  ? 'bg-transparent hover:bg-card/40'
                  : ANDON_STYLES[getAndonColorForStatus(ticket.status)].cardBgClass,
              draggedTicketId === ticket.id ? 'opacity-40 border-dashed scale-[0.99]' : ''
            ]"
          >
            <!-- Top Color Stripe -->
            <div
              class="h-1.5 w-full shrink-0"
              :class="ticket.isEscalated ? 'bg-muted' : ANDON_STYLES[getAndonColorForStatus(ticket.status)].stripeClass"
            />

            <div class="p-3.5 pt-1 space-y-2.5">
              <!-- Top Row: Number + Status Lamp + Priority + Escalated Pill -->
              <div class="flex items-center justify-between gap-1.5 flex-wrap">
                <div class="flex items-center gap-1.5">
                  <span
                    class="size-2 rounded-full shrink-0"
                    :class="ticket.isEscalated ? 'bg-rose-500' : ANDON_STYLES[getAndonColorForStatus(ticket.status)].dotClass"
                  />
                  <span class="text-2xs font-mono font-bold text-muted-foreground">{{ ticket.ticketNumber }}</span>
                </div>

                <div class="flex items-center gap-1">
                  <!-- Priority Badge -->
                  <Badge
                    variant="outline"
                    class="text-xs font-mono px-2 py-0.2 rounded-md"
                    :class="getAndonPriorityStyle(ticket.priority).badgeClass"
                  >
                    {{ tEnum('tickets.priority', ticket.priority) }}
                  </Badge>
                </div>
              </div>

              <!-- Escalation Banner if Active -->
              <div
                v-if="ticket.isEscalated"
                class="px-2 py-1 rounded-lg bg-rose-500/15 border border-rose-500/30 text-rose-700 dark:text-rose-300 text-xs font-bold flex items-center justify-between gap-1"
              >
                <div class="flex items-center gap-1 truncate">
                  <AlertTriangle class="size-3 shrink-0 text-rose-500" />
                  <EscalationLevelChip
                    data-testid="kanban-escalation-level"
                    :level="ticket.escalationLevel"
                    :is-escalated="ticket.isEscalated"
                    :acknowledged="ticket.escalationAcknowledged"
                    :acknowledged-by="ticket.escalationAcknowledgedBy"
                    :acknowledged-at="ticket.escalationAcknowledgedAt"
                  />
                  <span class="truncate font-semibold">{{ localizedStoredTargetLabel(ticket.escalationTarget) || ticket.escalationReason || t('tickets.kanban.escalated') }}</span>
                </div>
                <button
                  v-if="!cardReadOnly(ticket)"
                  type="button"
                  @click.stop="askDeescalate($event, ticket)"
                  class="text-xs underline hover:text-foreground shrink-0 font-medium cursor-pointer"
                  :aria-label="t('tickets.kanban.deescalateLabel', { number: ticket.ticketNumber })"
                  data-testid="kanban-deescalate"
                >
                  {{ t('tickets.kanban.deescalate') }}
                </button>
              </div>

              <!-- Ticket Title -->
              <h5 class="text-xs font-bold text-foreground group-hover:text-foreground/90 line-clamp-2 leading-snug">
                {{ ticketTitleText(ticket) }}
              </h5>

              <!-- Station & Machine Type -->
              <div class="flex items-center gap-1.5 flex-wrap">
                <p class="text-xs text-indigo-600 dark:text-indigo-400 font-bold truncate">
                  {{ ticket.stationName || t('tickets.kanban.plantStation') }}
                </p>
                <span v-if="ticket.machineType" class="text-2xs font-mono px-1 rounded bg-muted text-muted-foreground border border-border">
                  {{ ticket.machineType }}
                </span>
              </div>

              <!-- SLA due / overdue (server-set due date) -->
              <div
                v-if="slaOf(ticket)"
                class="flex items-center gap-1 text-xs font-mono"
                :class="slaOf(ticket)!.overdue ? 'text-rose-600 dark:text-rose-400 font-semibold' : 'text-muted-foreground'"
                data-testid="kanban-sla"
              >
                <CalendarClock class="w-3 h-3 shrink-0" aria-hidden="true" />
                <span>{{ slaOf(ticket)!.text }}</span>
              </div>

              <!-- SFC Workpiece Serial Badge -->
              <div v-if="ticket.sfc" class="flex items-center gap-1 text-xs font-mono text-cyan-600 dark:text-cyan-400">
                <Layers class="w-2.5 h-2.5 shrink-0" />
                <span class="truncate">{{ ticket.sfc }}</span>
              </div>

              <!-- Linked tasks that keep the ticket from closing -->
              <div
                v-if="closeBlockedByLinkedTasks(ticket)"
                class="flex items-center gap-1 text-xs font-semibold text-amber-700 dark:text-amber-300"
                data-testid="kanban-linked-tasks-open"
              >
                <Link2 class="w-2.5 h-2.5 shrink-0" />
                <span class="truncate">{{ closeBlockedByLinkedTasks(ticket) }}</span>
              </div>

              <!-- Pending Reason Pill -->
              <div
                v-if="ticket.status === 'Pending'"
                class="pt-1.5 border-t border-amber-500/20"
              >
                <button
                  :disabled="!!cardReadOnly(ticket)"
                  type="button"
                  @click.stop="openPendingSelector($event, ticket)"
                  class="w-full flex items-center justify-between gap-1 px-2 py-1 rounded-lg bg-amber-500/10 hover:bg-amber-500/20 border border-amber-500/30 text-amber-800 dark:text-amber-300 text-xs font-bold transition-colors text-left group/btn"
                  :title="t('tickets.kanban.pendingTitle')"
                >
                  <div class="flex items-center gap-1.5 truncate">
                    <span class="size-1.5 rounded-full bg-amber-500 shrink-0" />
                    <span class="">
                      {{ t('tickets.kanban.pendingPill', { reason: tEnum('tickets.pendingReason', ticket.pendingReason || 'None') }) }}
                    </span>
                  </div>
                  <ChevronDown class="w-3 h-3 text-amber-600 transition-transform shrink-0" />
                </button>
              </div>

              <!-- Tags list -->
              <div v-if="ticket.tags && ticket.tags.length > 0" class="flex flex-wrap gap-1">
                <span
                  v-for="tag in ticket.tags.slice(0, 3)"
                  :key="tag"
                  class="text-2xs font-mono px-1.5 py-0.5 rounded bg-muted text-muted-foreground border border-border"
                >
                  {{ tag }}
                </span>
                <span v-if="ticket.tags.length > 3" class="text-2xs text-muted-foreground self-center">
                  +{{ ticket.tags.length - 3 }}
                </span>
              </div>
            </div>

            <!-- Bottom Meta & Actions -->
            <div class="p-3.5 pt-2 border-t border-border/80 flex items-center justify-between gap-2 bg-muted/10">
              <div class="flex items-center gap-1.5 text-2xs text-muted-foreground truncate">
                <div class="size-4 rounded-full bg-muted flex items-center justify-center text-xs font-bold text-foreground shrink-0">
                  {{ assigneeName(ticket.assignedTechnicianName) ? assigneeName(ticket.assignedTechnicianName).charAt(0) : '?' }}
                </div>
                <span class="truncate font-medium">{{ assigneeName(ticket.assignedTechnicianName) || t('tickets.kanban.unassigned') }}</span>
              </div>

              <div v-if="!cardReadOnly(ticket)" class="flex items-center gap-1" data-testid="kanban-card-actions">
                <!-- Escalate Action (if not already escalated) -->
                <button
                  v-if="!ticket.isEscalated"
                  @click="openEscalateModal($event, ticket)"
                  class="px-2 py-1 bg-rose-500/10 hover:bg-rose-500/20 text-rose-700 dark:text-rose-400 text-xs font-bold rounded-lg border border-rose-500/30 transition-colors cursor-pointer"
                  :title="t('tickets.kanban.escalateTitle')"
                >
                  {{ t('tickets.kanban.escalate') }}
                </button>

                <!-- InProgress: Set Pending Action -->
                <button
                  v-if="col.id === 'InProgress'"
                  @click.stop="openPendingSelector($event, ticket)"
                  class="px-2 py-1 bg-amber-500/10 hover:bg-amber-500/20 text-amber-800 dark:text-amber-400 text-xs font-bold rounded-lg border border-amber-500/30 transition-colors cursor-pointer"
                  :title="t('tickets.kanban.setPendingTitle')"
                >
                  {{ t('tickets.kanban.setPending') }}
                </button>

                <!-- Pending: Direct Resolve Action -->
                <button
                  v-if="col.id === 'Pending'"
                  @click.stop="onQuickMove($event, ticket.id, 'Resolved')"
                  class="px-2 py-1 bg-emerald-500/10 hover:bg-emerald-500/20 text-emerald-800 dark:text-emerald-400 text-xs font-bold rounded-lg border border-emerald-500/30 transition-colors cursor-pointer"
                  :title="t('tickets.kanban.resolveTitle')"
                >
                  {{ t('tickets.kanban.resolve') }}
                </button>

                <!-- Quick Transition Button (Close is disabled while linked tasks are open, with the reason) -->
                <button
                  v-if="col.nextStatus"
                  @click="onQuickMove($event, ticket.id, col.nextStatus)"
                  class="px-2 py-1 bg-muted hover:bg-primary text-xs font-semibold text-foreground hover:text-primary-foreground rounded-lg transition-colors flex items-center gap-1 shrink-0 cursor-pointer shadow-2xs aria-disabled:opacity-50 aria-disabled:cursor-not-allowed aria-disabled:hover:bg-muted aria-disabled:hover:text-foreground"
                  :aria-disabled="quickCloseBlock(ticket, col.nextStatus) ? 'true' : undefined"
                  :title="quickCloseBlock(ticket, col.nextStatus) ? t('tickets.kanban.cannotClose', { reason: quickCloseBlock(ticket, col.nextStatus) }) : t('tickets.kanban.moveTo', { status: col.nextLabel })"
                  :data-testid="`kanban-quick-${col.nextStatus}`"
                >
                  <span>{{ col.nextLabel }}</span>
                  <ArrowRight class="w-2.5 h-2.5" />
                </button>
              </div>
            </div>
          </div>
          <!-- The next cards of a long column, on request -->
          <button
            v-if="columnRemaining(col.id) > 0"
            type="button"
            class="w-full py-2 rounded-lg border border-dashed border-border text-2xs font-semibold text-muted-foreground hover:text-foreground hover:bg-muted/40 transition-colors cursor-pointer"
            :data-testid="`kanban-more-${col.id}`"
            @click="columnShowMore(col.id)"
          >
            {{ t('tickets.kanban.showMore', { count: Math.min(KANBAN_COLUMN_PAGE, columnRemaining(col.id)) }) }}
            {{ t('tickets.kanban.notShown', { count: columnRemaining(col.id) }) }}
          </button>
        </div>
      </div>
    </div>

    <!-- ── Interactive Drawer: Select Pending Reason (Zero Overlay) ── -->
    <div
      v-if="activePendingTicket"
      role="dialog"
      class="fixed inset-y-0 right-0 z-40 w-full max-w-lg bg-card border-l border-border shadow-2xl flex flex-col animate-in slide-in-from-right duration-200"
    >
      <div class="p-5 border-b border-border bg-amber-500/10 flex items-center justify-between shrink-0">
        <div class="flex items-center gap-2.5 min-w-0">
          <Clock class="size-5 shrink-0 text-amber-800 dark:text-amber-300" />
          <div class="min-w-0">
            <h4 class="text-sm font-semibold text-foreground">
              {{ t('tickets.kanban.pendingDrawerTitle') }}
            </h4>
            <p class="text-2xs font-mono text-muted-foreground mt-0.5 truncate">
              {{ activePendingTicket.ticketNumber }} — {{ activePendingTicket.stationName }}
            </p>
          </div>
        </div>
        <div class="flex items-center gap-2 shrink-0">
          <NuxtLink
            :to="`/dashboard/tickets/${activePendingTicket.id}`"
            class="px-2.5 py-1.5 rounded-lg bg-primary text-primary-foreground text-xs font-bold hover:bg-primary/90 transition-colors flex items-center gap-1 cursor-pointer"
          >
            <span>{{ t('tickets.kanban.openFullPage') }}</span>
            <ArrowRight class="size-3" />
          </NuxtLink>
          <Button
            variant="ghost"
            size="icon"
            class="h-8 w-8 text-muted-foreground hover:text-foreground rounded-lg cursor-pointer"
            :aria-label="t('common.actions.close')"
            @click="closePendingSelector"
          >
            <X class="size-4" />
          </Button>
        </div>
      </div>

      <div class="p-5 space-y-4 flex-1 overflow-y-auto">
        <p class="text-xs text-muted-foreground leading-relaxed">
          {{ t('tickets.kanban.pendingPrompt') }}
        </p>

        <!-- 4 Canonical Pending Reasons -->
        <div class="grid grid-cols-2 gap-2">
          <button
            v-for="(cfg, rKey) in PENDING_REASON_CONFIGS"
            :key="rKey"
            type="button"
            @click="pendingDraftReason = rKey"
            class="p-2.5 rounded-lg border text-left flex items-start gap-2.5 transition-colors cursor-pointer"
            :class="pendingDraftReason === rKey
              ? 'border-amber-500 bg-amber-500/15 ring-2 ring-amber-500/30 text-foreground font-bold'
              : 'border-border bg-muted/30 text-muted-foreground hover:bg-muted/70 hover:text-foreground'"
          >
            <div class="p-1 rounded-md bg-background border border-border/80 text-foreground shrink-0 mt-0.5">
              <Package class="size-3.5 text-amber-600 dark:text-amber-400" />
            </div>
            <div class="min-w-0">
              <div class="text-xs font-semibold leading-tight">{{ tEnum('tickets.pendingReason', rKey) }}</div>
              <div class="text-2xs text-muted-foreground line-clamp-2 mt-0.5 leading-tight">
                {{ tEnum('tickets.pendingReasonHint', rKey) }}
              </div>
            </div>
          </button>
        </div>

        <!-- Pending Details Input -->
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-muted-foreground">
            {{ t('tickets.kanban.details') }}
          </label>
          <input
            v-model="pendingDraftDetails"
            type="text"
            :placeholder="t('tickets.kanban.detailsPlaceholder')"
            class="w-full px-3 py-2 bg-background border border-border rounded-lg text-xs text-foreground placeholder:text-muted-foreground focus:outline-hidden focus:ring-2 focus:ring-amber-500/50"
          />
        </div>
      </div>

      <div class="p-4 border-t border-border bg-muted/20 flex items-center justify-end gap-2 shrink-0">
        <Button
          variant="outline"
          size="sm"
          class="text-xs border-border cursor-pointer"
          @click="closePendingSelector"
        >
          {{ t('common.actions.cancel') }}
        </Button>
        <Button
          size="sm"
          class="bg-amber-600 hover:bg-amber-500 text-white font-semibold text-xs px-4 cursor-pointer"
          @click="applyPendingReason"
        >
          {{ t('tickets.kanban.applyPending') }}
        </Button>
      </div>
    </div>

    <!-- Ending an escalation is confirmed -->
    <ConfirmActionDialog
      :open="Boolean(deescalateTicket)"
      :title="deescalateTicket?.ticketNumber ? t('tickets.kanban.deescalateTitle', { number: deescalateTicket.ticketNumber }) : t('tickets.kanban.deescalateTitleGeneric')"
      :description="t('tickets.kanban.deescalateDescription')"
      :confirm-label="t('tickets.kanban.deescalate')"
      @update:open="(open: boolean) => { if (!open) deescalateTicket = null }"
      @confirm="confirmDeescalate"
    />

    <!-- Manual escalation onto a matrix level -->
    <TicketEscalateDialog
      :open="Boolean(activeEscalateTicket)"
      :ticket-id="activeEscalateTicket?.id ?? null"
      @update:open="(open: boolean) => { if (!open) activeEscalateTicket = null }"
      @escalated="handleEscalated"
    />
  </div>
</template>

<style scoped>
.custom-scrollbar::-webkit-scrollbar {
  height: 8px;
}
.custom-scrollbar::-webkit-scrollbar-track {
  background: rgba(15, 23, 42, 0.6);
  border-radius: 4px;
}
.custom-scrollbar::-webkit-scrollbar-thumb {
  background: rgba(51, 65, 85, 0.8);
  border-radius: 4px;
}
.custom-scrollbar::-webkit-scrollbar-thumb:hover {
  background: rgba(130, 143, 159, 0.6);
}
</style>
