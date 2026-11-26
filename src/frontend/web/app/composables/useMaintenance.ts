import { apiV1 } from '~/utils/apiV1'
import { ticketApiPath } from '~/utils/ticketApiPaths'
import { ref, onMounted, onUnmounted, getCurrentInstance } from 'vue'
import type {
  MaintenanceTicket,
  CreateTicketInput,
  TicketFilter,
  TicketMetrics,
  TicketStatus,
  PendingReason,
  EscalationHandoverState,
  TicketComment,
  MaintenanceEvent
} from '~/types/maintenance'
import { getMaintenanceService } from '~/services/maintenance'
import { fetchErrorMessage } from '~/utils/fetchError'
import { serverSlaFromFleetSummary, withServerSla, type ServerSlaSummary } from '~/utils/ticketSla'

// Global shared singleton state across all tabs, boards, and drawers
const globalTickets = ref<MaintenanceTicket[]>([])
const globalMetrics = ref<TicketMetrics | null>(null)
const globalSelectedTicket = ref<MaintenanceTicket | null>(null)
const globalIsLoading = ref(false)
/** Why the last ticket load failed (refused, expired session, unreachable); empty after a successful load. */
const globalLoadError = ref('')
const globalIsSyncing = ref(false)
const globalPendingOfflineCount = ref(0)
let globalUnsubscribeEvents: (() => void) | null = null
let listenerCount = 0
// Backend SLA figures (fleet summary), shared like the ticket list; refreshed after ticket changes.
const globalServerSla = ref<ServerSlaSummary | null>(null)
let slaRefreshTimer: ReturnType<typeof setTimeout> | null = null
const SLA_REFRESH_DEBOUNCE_MS = 3000

export const useMaintenance = () => {
  const service = getMaintenanceService()

  const tickets = globalTickets
  const metrics = globalMetrics
  const selectedTicket = globalSelectedTicket
  const isLoading = globalIsLoading
  const isSyncing = globalIsSyncing
  const pendingOfflineCount = globalPendingOfflineCount

  /** Reads the backend's SLA figures (`/api/v1/analytics/fleet-summary`); keeps the last value on failure. */
  const refreshServerSla = async () => {
    if (typeof $fetch === 'undefined') return
    try {
      globalServerSla.value = serverSlaFromFleetSummary(await apiV1('/api/v1/analytics/fleet-summary'))
    } catch {
      // Unreachable or refused: compliance shows as unknown, overdue falls back to the due dates.
    }
    if (metrics.value) metrics.value = withServerSla(metrics.value, globalServerSla.value, tickets.value)
  }

  /** Ticket changes move the SLA figures; one refresh per burst of live events. */
  const scheduleServerSlaRefresh = () => {
    if (slaRefreshTimer) clearTimeout(slaRefreshTimer)
    slaRefreshTimer = setTimeout(() => { slaRefreshTimer = null; void refreshServerSla() }, SLA_REFRESH_DEBOUNCE_MS)
  }

  // Helper to recalculate metrics on-demand in-place (SLA figures from the backend, see utils/ticketSla.ts)
  const recalculateMetrics = () => {
    const list = tickets.value
    const total = list.length
    const open = list.filter(t => t.status === 'Open').length
    const inProgress = list.filter(t => t.status === 'InProgress').length
    const pending = list.filter(t => t.status === 'Pending').length
    const resolved = list.filter(t => t.status === 'Resolved').length
    const closed = list.filter(t => t.status === 'Closed').length
    const escalated = list.filter(t => t.isEscalated).length
    const criticalOpen = list.filter(t => t.priority === 'Critical' && t.status !== 'Resolved' && t.status !== 'Closed').length

    metrics.value = withServerSla({
      totalTickets: total,
      openCount: open,
      inProgressCount: inProgress,
      pendingCount: pending,
      resolvedCount: resolved,
      closedCount: closed,
      escalatedCount: escalated,
      criticalCount: criticalOpen,
      overdueCount: 0,
      slaCompliancePercent: null
    }, globalServerSla.value, list)
    scheduleServerSlaRefresh()
  }

  // Atomic On-Demand Live Event Handler
  const handleLiveEvent = (event: MaintenanceEvent) => {
    switch (event.type) {
      case 'TicketCreated': {
        const created = event.ticket
        if (created && !tickets.value.some(t => t.id === created.id)) {
          tickets.value.unshift(created)
          recalculateMetrics()
        }
        break
      }

      case 'TicketUpdated': {
        const updated = event.ticket
        if (updated) {
          const idx = tickets.value.findIndex(t => t.id === updated.id)
          if (idx !== -1) {
            tickets.value[idx] = { ...tickets.value[idx], ...updated }
          } else {
            tickets.value.unshift(updated)
          }
          if (selectedTicket.value?.id === updated.id) {
            selectedTicket.value = { ...selectedTicket.value, ...updated }
          }
          recalculateMetrics()
        }
        break
      }

      case 'TicketDeleted': {
        if (event.ticketId) {
          tickets.value = tickets.value.filter(t => t.id !== event.ticketId)
          if (selectedTicket.value?.id === event.ticketId) {
            selectedTicket.value = null
          }
          recalculateMetrics()
        }
        break
      }

      case 'StatusChanged': {
        if (event.ticketId && event.status) {
          const t = tickets.value.find(item => item.id === event.ticketId)
          if (t) {
            t.status = event.status
            t.updatedAt = event.timestamp
            if (selectedTicket.value?.id === event.ticketId) {
              selectedTicket.value.status = event.status
              selectedTicket.value.updatedAt = event.timestamp
            }
            recalculateMetrics()
          }
        }
        break
      }

      case 'NewComment': {
        if (event.ticketId && event.comment) {
          const t = tickets.value.find(item => item.id === event.ticketId)
          if (t && !t.comments.some(c => c.id === event.comment?.id)) {
            t.comments.push(event.comment)
          }
          if (selectedTicket.value?.id === event.ticketId) {
            if (!selectedTicket.value.comments.some(c => c.id === event.comment?.id)) {
              selectedTicket.value.comments.push(event.comment)
            }
          }
        }
        break
      }
    }
  }

  const fetchTickets = async (filter?: TicketFilter) => {
    isLoading.value = true
    try {
      const [ticketList, metricsData] = await Promise.all([
        service.getTickets(filter),
        service.getMetrics()
      ])
      tickets.value = ticketList
      metrics.value = withServerSla(metricsData, globalServerSla.value, ticketList)
      globalLoadError.value = ''
      void refreshServerSla()
    } catch (caught) {
      // The providers throw a refusal or failure instead of answering from elsewhere; the list keeps its last
      // content and the error is shown by the pages (`loadError`), never an unhandled rejection.
      globalLoadError.value = fetchErrorMessage(caught, 'The tickets could not be loaded.')
    } finally {
      isLoading.value = false
    }
  }

  const createTicket = async (input: CreateTicketInput) => {
    const created = await service.createTicket(input)
    if (!tickets.value.some(t => t.id === created.id)) {
      tickets.value.unshift(created)
    }
    recalculateMetrics()
    return created
  }

  // Optimistic UI status transition
  const updateStatus = async (
    id: string,
    status: TicketStatus,
    technicianName?: string,
    extra?: Record<string, any>
  ) => {
    const target = tickets.value.find(t => t.id === id)
    const prevStatus = target?.status
    const prevReason = target?.pendingReason
    const prevDetails = target?.pendingDetails

    if (target) {
      target.status = status
      if (extra?.pendingReason !== undefined) target.pendingReason = extra.pendingReason
      if (extra?.pendingDetails !== undefined) target.pendingDetails = extra.pendingDetails
      target.updatedAt = new Date().toISOString()
      if (selectedTicket.value?.id === id) {
        selectedTicket.value.status = status
        if (extra?.pendingReason !== undefined) selectedTicket.value.pendingReason = extra.pendingReason
        if (extra?.pendingDetails !== undefined) selectedTicket.value.pendingDetails = extra.pendingDetails
      }
      recalculateMetrics()
    }

    try {
      const updated = await service.updateTicketStatus(id, status, technicianName, extra)
      if (target && updated) {
        Object.assign(target, updated)
      }
      return updated
    } catch (err) {
      if (target && prevStatus) {
        target.status = prevStatus
        target.pendingReason = prevReason
        target.pendingDetails = prevDetails
        if (selectedTicket.value?.id === id) {
          selectedTicket.value.status = prevStatus
          selectedTicket.value.pendingReason = prevReason
          selectedTicket.value.pendingDetails = prevDetails
        }
        recalculateMetrics()
      }
      throw err
    }
  }

  const setPending = async (
    ticketId: string,
    pendingReason: PendingReason,
    pendingDetails?: string
  ) => {
    return await updateStatus(ticketId, 'Pending', undefined, { pendingReason, pendingDetails })
  }

  const escalateTicket = async (
    ticketId: string,
    reason: string,
    escalatedBy?: string,
    handoverState?: EscalationHandoverState,
    escalationTarget?: string
  ) => {
    const target = tickets.value.find(t => t.id === ticketId)
    if (target) {
      target.isEscalated = true
      target.escalationReason = reason
      target.escalatedBy = escalatedBy || 'Operator'
      target.escalatedAt = new Date().toISOString()
      target.escalationHandoverState = handoverState || 'Notification'
      target.escalationTarget = escalationTarget || 'Plant Operations'
      if (selectedTicket.value?.id === ticketId) {
        selectedTicket.value.isEscalated = true
        selectedTicket.value.escalationReason = reason
        selectedTicket.value.escalatedBy = escalatedBy || 'Operator'
        selectedTicket.value.escalatedAt = new Date().toISOString()
        selectedTicket.value.escalationHandoverState = handoverState || 'Notification'
        selectedTicket.value.escalationTarget = escalationTarget || 'Plant Operations'
      }
      recalculateMetrics()
    }

    try {
      return await service.escalate(
        ticketId,
        reason,
        escalatedBy || 'Operator',
        handoverState || 'Notification',
        escalationTarget
      )
    } catch (err) {
      // Fallback to PATCH /api/tickets/{id}
      return await $fetch(ticketApiPath(ticketId), {
        method: 'PATCH',
        body: {
          isEscalated: true,
          escalationReason: reason,
          escalatedBy: escalatedBy || 'Operator',
          escalatedAt: new Date().toISOString(),
          escalationHandoverState: handoverState || 'Notification',
          escalationTarget: escalationTarget || 'Plant Operations'
        }
      })
    }
  }

  const resolveEscalation = async (ticketId: string, resolvedBy?: string) => {
    const target = tickets.value.find(t => t.id === ticketId)
    if (target) {
      target.isEscalated = false
      target.escalationReason = null
      target.escalationClosedBy = resolvedBy || 'Operator'
      target.escalationClosedAt = new Date().toISOString()
      if (selectedTicket.value?.id === ticketId) {
        selectedTicket.value.isEscalated = false
        selectedTicket.value.escalationReason = null
        selectedTicket.value.escalationClosedBy = resolvedBy || 'Operator'
        selectedTicket.value.escalationClosedAt = new Date().toISOString()
      }
      recalculateMetrics()
    }

    try {
      return await service.resolveEscalation(ticketId, resolvedBy || 'Operator')
    } catch {
      // The BFF answers `{ success, ticket }`; callers expect the ticket itself.
      const res = await $fetch<{ success: boolean; ticket: MaintenanceTicket }>(ticketApiPath(ticketId), {
        method: 'PATCH',
        body: {
          isEscalated: false,
          escalationReason: null,
          escalationClosedBy: resolvedBy || 'Operator',
          escalationClosedAt: new Date().toISOString()
        }
      })
      return res.ticket
    }
  }

  const addComment = async (ticketId: string, authorName: string, content: string): Promise<TicketComment> => {
    const comment = await service.addComment(ticketId, authorName, content)
    const target = tickets.value.find(t => t.id === ticketId)
    if (target && !target.comments.some(c => c.id === comment.id)) {
      target.comments.push(comment)
    }
    if (selectedTicket.value && selectedTicket.value.id === ticketId) {
      if (!selectedTicket.value.comments.some(c => c.id === comment.id)) {
        selectedTicket.value.comments.push(comment)
      }
    }
    return comment
  }

  let syncTimer: ReturnType<typeof setInterval> | null = null
  if (getCurrentInstance()) {
    onMounted(() => {
      listenerCount++
      fetchTickets()

      if (!globalUnsubscribeEvents) {
        globalUnsubscribeEvents = service.subscribeToEvents(handleLiveEvent)
      }

      syncTimer = setInterval(async () => {
        try {
          if (service.getPendingSyncCount) {
            pendingOfflineCount.value = await service.getPendingSyncCount()
          }
        } catch {
          // The pending-sync badge keeps its last value until the next tick.
        }
      }, 5000)
    })

    onUnmounted(() => {
      listenerCount--
      if (syncTimer) clearInterval(syncTimer)
      if (listenerCount <= 0 && globalUnsubscribeEvents) {
        globalUnsubscribeEvents()
        globalUnsubscribeEvents = null
      }
    })
  }

  const reserveTicket = async (ticketId: string, technicianName: string) => {
    const updated = await service.reserveTicket(ticketId, technicianName)
    const target = tickets.value.find(t => t.id === ticketId)
    if (target && updated) {
      Object.assign(target, updated)
    }
    if (selectedTicket.value?.id === ticketId && updated) {
      Object.assign(selectedTicket.value, updated)
    }
    recalculateMetrics()
    return updated
  }

  const qrPickup = async (ticketId: string, technicianName?: string) => {
    const updated = await service.qrPickup(ticketId, technicianName)
    const target = tickets.value.find(t => t.id === ticketId)
    if (target && updated) {
      Object.assign(target, updated)
    }
    if (selectedTicket.value?.id === ticketId && updated) {
      Object.assign(selectedTicket.value, updated)
    }
    recalculateMetrics()
    return updated
  }

  const editWithHistory = async (
    ticketId: string,
    updates: Partial<MaintenanceTicket>,
    editorName: string,
    reason?: string
  ) => {
    const updated = await service.editWithHistory(ticketId, updates, editorName, reason)
    const target = tickets.value.find(t => t.id === ticketId)
    if (target && updated) {
      Object.assign(target, updated)
    }
    if (selectedTicket.value?.id === ticketId && updated) {
      Object.assign(selectedTicket.value, updated)
    }
    recalculateMetrics()
    return updated
  }

  const getStoppageStats = async () => {
    if (service.getStoppageStats) {
      return await service.getStoppageStats()
    }
    return null
  }

  return {
    tickets,
    metrics,
    selectedTicket,
    isLoading,
    loadError: globalLoadError,
    isSyncing,
    pendingOfflineCount,
    fetchTickets,
    createTicket,
    updateStatus,
    setPending,
    escalateTicket,
    resolveEscalation,
    reserveTicket,
    qrPickup,
    editWithHistory,
    getStoppageStats,
    addComment,
    recalculateMetrics,
    handleLiveEvent,
    /** Backend SLA figures (compliance, breached / at-risk open tickets); null until loaded. */
    serverSla: globalServerSla,
    refreshServerSla
  }
}
