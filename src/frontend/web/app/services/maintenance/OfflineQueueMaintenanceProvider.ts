import { apiV1 } from '~/utils/apiV1'
import { openDB, type IDBPDatabase } from 'idb'
import { fetchErrorStatus, isRequestRefused } from '~/utils/fetchError'

/** The BFF's answer when the backend did not answer in time: the outcome of a write is unknown. */
const GATEWAY_TIMEOUT = 504
import type {
  IMaintenanceService,
  MaintenanceTicket,
  CreateTicketInput,
  TicketFilter,
  TicketMetrics,
  MaintenanceEvent,
  TicketStatus,
  TicketComment,
  PendingReason,
  EscalationHandoverState,
  StoppageStats
} from '~/types/maintenance'

const DB_NAME = 'heimdall-maintenance-db'
const DB_VERSION = 1
const STORE_TICKETS = 'cached-tickets'
const STORE_QUEUE = 'offline-mutation-queue'

function openMaintenanceDb(): Promise<IDBPDatabase> {
  return openDB(DB_NAME, DB_VERSION, {
    upgrade(db) {
      if (!db.objectStoreNames.contains(STORE_TICKETS)) {
        db.createObjectStore(STORE_TICKETS, { keyPath: 'id' })
      }
      if (!db.objectStoreNames.contains(STORE_QUEUE)) {
        db.createObjectStore(STORE_QUEUE, { autoIncrement: true, keyPath: 'queueId' })
      }
    }
  })
}

/**
 * Empties the cached tickets and the offline queue at sign-out (security review r10 D-2): the next person at a shared
 * browser must not read the previous user's tickets, and changes still queued would be replayed with the next user's
 * session, as theirs. Unsent offline changes are therefore discarded.
 */
export async function clearOfflineTicketData(): Promise<void> {
  if (typeof indexedDB === 'undefined') return
  const db = await openMaintenanceDb()
  try {
    const tx = db.transaction([STORE_TICKETS, STORE_QUEUE], 'readwrite')
    await Promise.all([tx.objectStore(STORE_TICKETS).clear(), tx.objectStore(STORE_QUEUE).clear(), tx.done])
  } finally {
    db.close()
  }
}

export class OfflineQueueMaintenanceProvider implements IMaintenanceService {
  private dbPromise: Promise<IDBPDatabase> | null = null
  private isOnline = true
  private eventListeners: Set<(event: MaintenanceEvent) => void> = new Set()

  constructor(private innerProvider: IMaintenanceService) {
    if (typeof window !== 'undefined' && typeof indexedDB !== 'undefined') {
      this.isOnline = typeof navigator !== 'undefined' ? navigator.onLine : true
      window.addEventListener('online', () => this.handleOnline())
      window.addEventListener('offline', () => { this.isOnline = false })
      this.initDB()
      this.innerProvider.subscribeToEvents(event => this.notifyListeners(event))
    }
  }

  private getDB(): Promise<IDBPDatabase> {
    if (typeof indexedDB === 'undefined') {
      return Promise.reject(new Error('IndexedDB not available in current runtime'))
    }
    if (!this.dbPromise) {
      this.dbPromise = openMaintenanceDb()
    }
    return this.dbPromise
  }

  private async initDB() {
    try {
      await this.getDB()
      if (this.isOnline) {
        await this.replayOfflineQueue()
      }
    } catch (e) {
      console.warn('IndexedDB initialization skipped or failed:', e)
    }
  }

  private async handleOnline() {
    this.isOnline = true
    await this.replayOfflineQueue()
  }

  public async replayOfflineQueue() {
    if (!this.isOnline) return
    try {
      const db = await this.getDB()
      const queue = await db.getAll(STORE_QUEUE)
      if (!queue || queue.length === 0) return

      for (const item of queue) {
        try {
          if (item.action === 'CREATE') {
            await this.innerProvider.createTicket(item.payload)
          } else if (item.action === 'STATUS_UPDATE') {
            await this.innerProvider.updateTicketStatus(item.payload.id, item.payload.status)
          } else if (item.action === 'COMMENT') {
            await this.innerProvider.addComment(item.payload.ticketId, item.payload.authorName, item.payload.content)
          }
          await db.delete(STORE_QUEUE, item.queueId)
        } catch (e) {
          console.error('Failed to replay offline mutation:', item, e)
        }
      }
      this.notifyListeners({
        type: 'TicketUpdated',
        timestamp: new Date().toISOString()
      })
    } catch (e) {
      console.error('Error replaying offline queue:', e)
    }
  }

  public async getPendingCount(): Promise<number> {
    try {
      const db = await this.getDB()
      return await db.count(STORE_QUEUE)
    } catch {
      return 0
    }
  }

  private notifyListeners(event: MaintenanceEvent) {
    this.eventListeners.forEach((listener) => {
      try {
        listener(event)
      } catch (e) {
        console.error('Error in offline decorator event listener:', e)
      }
    })
  }

  public async getTickets(filter?: TicketFilter): Promise<MaintenanceTicket[]> {
    if (this.isOnline) {
      try {
        const liveTickets = await this.innerProvider.getTickets(filter)
        // Cache in background
        this.cacheTickets(liveTickets)
        return liveTickets
      } catch (caught) {
        // Only an unreachable server falls back to the cache; a refusal (403, 404, ...) is shown as one.
        if (isRequestRefused(caught)) throw caught
      }
    }

    // Offline mode: read from cache
    try {
      const db = await this.getDB()
      let cached: MaintenanceTicket[] = await db.getAll(STORE_TICKETS)
      if (filter?.status && filter.status !== 'all') {
        cached = cached.filter(t => t.status === filter.status)
      }
      if (filter?.priority && filter.priority !== 'all') {
        cached = cached.filter(t => t.priority === filter.priority)
      }
      return cached
    } catch {
      return []
    }
  }

  private async cacheTickets(tickets: MaintenanceTicket[]) {
    try {
      const db = await this.getDB()
      const tx = db.transaction(STORE_TICKETS, 'readwrite')
      for (const t of tickets) {
        await tx.store.put(t)
      }
      await tx.done
    } catch {
      // Ignore cache write errors
    }
  }

  public async getTicketById(id: string): Promise<MaintenanceTicket | null> {
    if (this.isOnline) {
      try {
        return await this.innerProvider.getTicketById(id)
      } catch (caught) {
        if (isRequestRefused(caught)) throw caught
      }
    }
    try {
      const db = await this.getDB()
      return (await db.get(STORE_TICKETS, id)) || null
    } catch {
      return null
    }
  }

  public async createTicket(input: CreateTicketInput): Promise<MaintenanceTicket> {
    if (this.isOnline) {
      try {
        const created = await this.innerProvider.createTicket(input)
        const db = await this.getDB()
        await db.put(STORE_TICKETS, created)
        return created
      } catch (caught) {
        // Queued offline only when the server could not be reached; a refused ticket is thrown, not kept. A timeout
        // (504) is thrown too: the backend may have created the ticket, and a queued copy would be a duplicate.
        if (isRequestRefused(caught) || fetchErrorStatus(caught) === GATEWAY_TIMEOUT) throw caught
      }
    }

    // Queue mutation in IndexedDB
    const fakeId = `tkt-offline-${Date.now()}`
    const fakeTicket: MaintenanceTicket = {
      id: fakeId,
      ticketNumber: `TKT-OFFLINE-${Date.now().toString().slice(-4)}`,
      title: input.title,
      description: input.description,
      stationId: input.stationId,
      stationName: input.stationName,
      controllerId: input.controllerId,
      controllerName: input.controllerName,
      status: 'Open',
      priority: input.priority,
      reportedByUserName: input.reportedByUserName || 'Offline User',
      assignedTechnicianName: input.assignedTechnicianName,
      createdAt: new Date().toISOString(),
      updatedAt: new Date().toISOString(),
      comments: [],
      attachments: [],
      isOfflinePending: true
    }

    try {
      const db = await this.getDB()
      await db.add(STORE_QUEUE, { action: 'CREATE', payload: input })
      await db.put(STORE_TICKETS, fakeTicket)
    } catch (e) {
      console.warn('Failed to queue offline ticket:', e)
    }

    this.notifyListeners({
      type: 'TicketCreated',
      ticket: fakeTicket,
      ticketId: fakeId,
      timestamp: new Date().toISOString()
    })

    return fakeTicket
  }

  public async updateTicket(id: string, updates: Partial<MaintenanceTicket>): Promise<MaintenanceTicket> {
    if (this.isOnline) {
      return await this.innerProvider.updateTicket(id, updates)
    }
    const db = await this.getDB()
    const existing = await db.get(STORE_TICKETS, id)
    if (existing) {
      const updated = { ...existing, ...updates, updatedAt: new Date().toISOString() }
      await db.put(STORE_TICKETS, updated)
      return updated
    }
    throw new Error('Ticket not found in offline storage')
  }

  public async updateTicketStatus(id: string, status: TicketStatus, technicianName?: string, extra?: Record<string, any>): Promise<MaintenanceTicket> {
    if (this.isOnline) {
      return await this.innerProvider.updateTicketStatus(id, status, technicianName, extra)
    }

    const db = await this.getDB()
    await db.add(STORE_QUEUE, { action: 'STATUS_UPDATE', payload: { id, status, ...extra } })
    const existing = await db.get(STORE_TICKETS, id)
    if (existing) {
      existing.status = status
      if (extra?.pendingReason !== undefined) existing.pendingReason = extra.pendingReason
      if (extra?.pendingDetails !== undefined) existing.pendingDetails = extra.pendingDetails
      if (extra?.isEscalated !== undefined) existing.isEscalated = extra.isEscalated
      if (extra?.escalationReason !== undefined) existing.escalationReason = extra.escalationReason
      existing.updatedAt = new Date().toISOString()
      await db.put(STORE_TICKETS, existing)
    }

    this.notifyListeners({
      type: 'StatusChanged',
      ticketId: id,
      status,
      timestamp: new Date().toISOString()
    })

    // Not in the offline cache: answer with what is known (the queued mutation syncs the rest).
    return existing || ({ id, status, ...extra } as MaintenanceTicket)
  }

  public async setPending(id: string, reason: PendingReason, details?: string): Promise<MaintenanceTicket> {
    if (this.isOnline) {
      return await this.innerProvider.setPending(id, reason, details)
    }
    return this.updateTicketStatus(id, 'Pending', undefined, { pendingReason: reason, pendingDetails: details })
  }

  public async escalate(
    id: string,
    reason: string,
    escalatedBy: string,
    handoverState: EscalationHandoverState = 'Notification',
    target?: string
  ): Promise<MaintenanceTicket> {
    if (this.isOnline) {
      return await this.innerProvider.escalate(id, reason, escalatedBy, handoverState, target)
    }
    return this.updateTicket(id, {
      isEscalated: true,
      escalationReason: reason,
      escalatedBy,
      escalationHandoverState: handoverState,
      escalationTarget: target || 'DedicatedEngineer',
      escalatedAt: new Date().toISOString()
    })
  }

  public async resolveEscalation(id: string, resolvedBy: string): Promise<MaintenanceTicket> {
    if (this.isOnline) {
      return await this.innerProvider.resolveEscalation(id, resolvedBy)
    }
    return this.updateTicket(id, {
      isEscalated: false,
      escalationReason: null,
      escalationClosedBy: resolvedBy,
      escalationClosedAt: new Date().toISOString()
    })
  }

  public async reserveTicket(id: string, technicianName: string): Promise<MaintenanceTicket> {
    if (this.isOnline) {
      return await this.innerProvider.reserveTicket(id, technicianName)
    }
    return this.updateTicket(id, {
      reservedBy: technicianName,
      assignedTechnicianName: technicianName
    })
  }

  public async qrPickup(id: string, technicianName?: string): Promise<MaintenanceTicket> {
    if (this.isOnline) {
      return await this.innerProvider.qrPickup(id, technicianName)
    }
    const now = new Date()
    return this.updateTicket(id, {
      status: 'InProgress',
      startedAt: now.toISOString(),
      qrScannedAt: now.toISOString(),
      assignedTechnicianName: technicianName,
      reservedBy: technicianName
    })
  }

  public async editWithHistory(
    id: string,
    updates: Partial<MaintenanceTicket>,
    editorName: string,
    reason?: string
  ): Promise<MaintenanceTicket> {
    if (this.isOnline) {
      return await this.innerProvider.editWithHistory(id, updates, editorName, reason)
    }
    return this.updateTicket(id, updates)
  }

  public async getStoppageStats(): Promise<StoppageStats> {
    if (this.isOnline && this.innerProvider.getStoppageStats) {
      return await this.innerProvider.getStoppageStats()
    }
    // No invented zeros: a failure is thrown and the caller shows "no data".
    return await apiV1<StoppageStats>('tickets/stoppage-stats')
  }

  public async addComment(ticketId: string, authorName: string, content: string): Promise<TicketComment> {
    if (this.isOnline) {
      return await this.innerProvider.addComment(ticketId, authorName, content)
    }

    const db = await this.getDB()
    await db.add(STORE_QUEUE, { action: 'COMMENT', payload: { ticketId, authorName, content } })
    const comment: TicketComment = {
      id: `c-offline-${Date.now()}`,
      ticketId,
      authorName,
      content,
      createdAt: new Date().toISOString()
    }

    const ticket = await db.get(STORE_TICKETS, ticketId)
    if (ticket) {
      ticket.comments = ticket.comments || []
      ticket.comments.push(comment)
      await db.put(STORE_TICKETS, ticket)
    }

    return comment
  }

  public async getMetrics(): Promise<TicketMetrics> {
    if (this.isOnline) {
      try {
        return await this.innerProvider.getMetrics()
      } catch (caught) {
        // Counted from the cached tickets only when the server could not be reached.
        if (isRequestRefused(caught)) throw caught
      }
    }
    const tickets = await this.getTickets()
    return {
      totalTickets: tickets.length,
      openCount: tickets.filter(t => t.status === 'Open').length,
      inProgressCount: tickets.filter(t => t.status === 'InProgress').length,
      pendingCount: tickets.filter(t => t.status === 'Pending').length,
      resolvedCount: tickets.filter(t => t.status === 'Resolved').length,
      closedCount: tickets.filter(t => t.status === 'Closed').length,
      escalatedCount: tickets.filter(t => t.isEscalated && t.status !== 'Resolved' && t.status !== 'Closed').length,
      criticalCount: tickets.filter(t => t.priority === 'Critical').length,
      overdueCount: 0,
      slaCompliancePercent: null // backend figure, applied by useMaintenance (utils/ticketSla.ts)
    }
  }

  public subscribeToEvents(listener: (event: MaintenanceEvent) => void): () => void {
    this.eventListeners.add(listener)
    return () => {
      this.eventListeners.delete(listener)
    }
  }

  /** Station subscriptions belong to the live connection of the inner provider. */
  public subscribeStations(stationIds: Iterable<string | null | undefined>): () => void {
    return this.innerProvider.subscribeStations?.(stationIds) ?? (() => {})
  }

  public holdFleetTelemetry(): () => void {
    return this.innerProvider.holdFleetTelemetry?.() ?? (() => {})
  }
}
