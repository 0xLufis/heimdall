import { normalizeAgentLifecycleEvent } from '~/utils/agentLifecycle'
import { backendTicketNumber, escalationHandoverStateName, machineAlarmFields, parseJsonColumn, pendingReasonName } from '~/utils/backendTicketFields'
import { ticketApiPath } from '~/utils/ticketApiPaths'
import { blockingTaskCountOf } from '~/utils/taskTracking'
import { type HubConnection, HubConnectionBuilder, HubConnectionState, LogLevel, HttpTransportType } from '@microsoft/signalr'
import { StationSubscriptionRegistry, subscriptionCalls } from '~/utils/stationSubscriptions'
import type { LuaAccessRequest, LuaScriptRun } from '~/types/lua'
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
  TicketPriority,
  EscalationHandoverState,
  TaskBoardChangeEvent
} from '~/types/maintenance'

/** Same-origin hub path: the BFF (HTTP legs) and the reverse proxy (WebSocket) route it to the backend. */
export const DEFAULT_HUB_URL = '/hubs/maintenance'

/** `runtimeConfig.public.signalrHubUrl` (SIGNALR_HUB_URL) when set, else the same-origin hub path. */
function resolveHubUrl(): string {
  try {
    const configured = useRuntimeConfig?.()?.public?.signalrHubUrl as string | undefined
    if (configured) return configured
  } catch {
    // Outside a Nuxt app (unit tests): no runtime config.
  }
  return DEFAULT_HUB_URL
}

export class HeimdallSignalRMaintenanceProvider implements IMaintenanceService {
  private hubConnection: HubConnection | null = null
  private eventListeners: Set<(event: MaintenanceEvent) => void> = new Set()
  private isConnecting = false
  private hubUrl: string
  /** Station subscriptions wanted by mounted consumers, and what the live connection has applied. */
  private stationRegistry = new StationSubscriptionRegistry()
  private appliedStations = new Set<string>()
  private subscriptionSync: Promise<void> = Promise.resolve()

  constructor(hubUrl?: string) {
    this.hubUrl = hubUrl || resolveHubUrl()
    this.initSignalR()
  }

  private async initSignalR() {
    if (typeof window === 'undefined' || this.hubConnection || this.isConnecting) return

    try {
      this.isConnecting = true
      this.hubConnection = new HubConnectionBuilder()
        .withUrl(this.hubUrl, {
          transport: HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
          // The httpOnly session cookie authenticates the hub (no access-token factory: scripts
          // cannot read that cookie, and exposing the session token to them would defeat it).
          withCredentials: true
        })
        .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
        .configureLogging(LogLevel.Warning)
        .build()

      // A reconnect is a new server connection: it is back in the organisation-wide station group,
      // so the station subscriptions are applied again from scratch.
      this.hubConnection.onreconnected(() => this.handleReconnected())
      this.hubConnection.onclose(() => this.appliedStations.clear())

      this.hubConnection.on('TicketCreated', (ticket: any) => {
        const normalized = this.normalizeTicket(ticket)
        this.notifyListeners({
          type: 'TicketCreated',
          ticket: normalized,
          ticketId: normalized.id,
          timestamp: new Date().toISOString()
        })
      })

      this.hubConnection.on('TicketUpdated', (ticket: any) => {
        const normalized = this.normalizeTicket(ticket)
        this.notifyListeners({
          type: 'TicketUpdated',
          ticket: normalized,
          ticketId: normalized.id,
          timestamp: new Date().toISOString()
        })
      })

      this.hubConnection.on('StatusChanged', (ticketId: string, status: string) => {
        this.notifyListeners({
          type: 'StatusChanged',
          ticketId,
          status: status as TicketStatus,
          timestamp: new Date().toISOString()
        })
      })

      this.hubConnection.on('NewTicketComment', (ticketId: string, comment: TicketComment) => {
        this.notifyListeners({
          type: 'NewComment',
          ticketId,
          comment,
          timestamp: new Date().toISOString()
        })
      })

      this.hubConnection.on('CriticalAlertRaised', (stationName: string, message: string) => {
        this.notifyListeners({
          type: 'CriticalAlert',
          stationName,
          message,
          timestamp: new Date().toISOString()
        })
      })

      this.hubConnection.on('TicketDeleted', (ticketId: string) => {
        this.notifyListeners({
          type: 'TicketDeleted',
          ticketId,
          timestamp: new Date().toISOString()
        })
      })

      this.hubConnection.on('ReceiveNotification', (message: string) => {
        this.notifyListeners({
          type: 'ReceiveNotification',
          message,
          timestamp: new Date().toISOString()
        })
      })

      // Agent started / stopping / lost its connection (backend AgentLifecycleBroadcastDto).
      this.hubConnection.on('AgentLifecycleChanged', (dto: unknown) => {
        const lifecycle = normalizeAgentLifecycleEvent(dto)
        if (!lifecycle) return
        this.notifyListeners({
          type: 'AgentLifecycleChanged',
          lifecycle,
          hostname: lifecycle.hostname ?? undefined,
          message: lifecycle.message,
          timestamp: new Date().toISOString()
        })
      })

      // itemIds: the changed items of an item change (create, edit, stock movement, delete); none for agent reports and imports.
      this.hubConnection.on('InventoryUpdated', (source: string, hostname: string, mac: string, itemIds?: string[] | null) => {
        this.notifyListeners({
          type: 'InventoryUpdated',
          source,
          hostname,
          mac,
          itemIds: Array.isArray(itemIds) ? itemIds : null,
          timestamp: new Date().toISOString()
        })
      })

      this.hubConnection.on('TelemetryReceived', (hostname: string, mac: string, summary: any) => {
        this.notifyListeners({
          type: 'TelemetryReceived',
          hostname,
          mac,
          summary,
          timestamp: new Date().toISOString()
        })
      })

      this.hubConnection.on('StationTelemetryReceived', (stationId: string, kpi: any) => {
        this.notifyListeners({
          type: 'StationTelemetryReceived',
          stationName: stationId,
          summary: kpi,
          timestamp: new Date().toISOString()
        })
      })

      this.hubConnection.on('StationOscillationReceived', (stationId: string, oscillation: any) => {
        this.notifyListeners({
          type: 'StationOscillationReceived',
          stationName: stationId,
          summary: oscillation,
          timestamp: new Date().toISOString()
        })
      })

      // A backend alert rule fired (AlertRaisedBroadcastDto); useAlertRules prepends it.
      this.hubConnection.on('AlertRaised', (alert: Record<string, unknown>) => {
        this.notifyListeners({
          type: 'AlertRaised',
          alert,
          stationName: typeof alert?.stationId === 'string' ? alert.stationId : undefined,
          message: typeof alert?.message === 'string' ? alert.message : undefined,
          timestamp: new Date().toISOString()
        })
      })

      // A scheduled / run-now Lua script run finished (LuaScriptRunDto); the scripts page updates its history.
      this.hubConnection.on('LuaScriptRunFinished', (run: LuaScriptRun) => {
        this.notifyListeners({
          type: 'LuaScriptRunFinished',
          luaRun: run,
          timestamp: new Date().toISOString()
        })
      })

      // A Lua access request was filed, decided, revoked or invalidated (LuaAccessRequestDto), sent to the
      // script's organisation and platform administrators; the access screens and the sidebar count refresh.
      this.hubConnection.on('LuaAccessRequestChanged', (request: LuaAccessRequest) => {
        this.notifyListeners({
          type: 'LuaAccessRequestChanged',
          luaAccessRequest: request,
          timestamp: new Date().toISOString()
        })
      })

      // A board task changed (created, edited, moved, deleted, blockers, comments; REST or Lua): ids only, sent to
      // the task's organisation and platform administrators. The task board, the task page and the overview
      // re-read the tasks it names (composables/useTaskBoardLive.ts).
      this.hubConnection.on('TaskBoardChanged', (change: unknown) => {
        this.notifyListeners({
          type: 'TaskBoardChanged',
          taskBoardChange: change as TaskBoardChangeEvent,
          timestamp: new Date().toISOString()
        })
      })

      // The backend still broadcasts the raw per-block `PlcMemoryReceived` event, but the UI consumes
      // the station-level events derived from the same block (StationTelemetryReceived /
      // StationOscillationReceived). Without a registered handler SignalR logs a warning for every
      // message, which floods the console at PLC sample rate, so it is acknowledged and dropped here.
      this.hubConnection.on('PlcMemoryReceived', () => {})

      await this.hubConnection.start()
      this.syncStationSubscriptions()
    } catch (err) {
      console.warn('SignalR Hub connection failed, fallback mode active:', err)
    } finally {
      this.isConnecting = false
    }
  }

  /**
   * Narrows this connection's station telemetry to `stationIds` while the returned release function
   * has not been called (see utils/stationSubscriptions.ts: any fleet-wide holder keeps it wide).
   */
  subscribeStations(stationIds: Iterable<string | null | undefined>): () => void {
    const token = this.stationRegistry.acquire(stationIds)
    this.syncStationSubscriptions()
    return () => { this.stationRegistry.release(token); this.syncStationSubscriptions() }
  }

  /** Keeps the organisation-wide station telemetry for a consumer that shows the whole fleet. */
  holdFleetTelemetry(): () => void {
    const token = this.stationRegistry.acquireFleet()
    this.syncStationSubscriptions()
    return () => { this.stationRegistry.release(token); this.syncStationSubscriptions() }
  }

  /** The server forgot this connection's station groups: apply the plan from scratch. */
  private handleReconnected() {
    this.appliedStations.clear()
    this.syncStationSubscriptions()
  }

  /** Applies the registry's plan to the connected hub; calls are serialized. */
  private syncStationSubscriptions() {
    this.subscriptionSync = this.subscriptionSync.then(async () => {
      const connection = this.hubConnection
      if (!connection || connection.state !== HubConnectionState.Connected) return
      for (const call of subscriptionCalls(this.appliedStations, this.stationRegistry.plan())) {
        try {
          if (call.method === 'SubscribeStations') {
            const now = await connection.invoke<string[]>('SubscribeStations', call.ids)
            for (const id of now ?? call.ids ?? []) this.appliedStations.add(String(id).toLowerCase())
          } else {
            await connection.invoke('Unsubscribe', call.ids)
            if (call.ids === null) this.appliedStations.clear()
            else call.ids.forEach(id => this.appliedStations.delete(id))
          }
        } catch (err) {
          console.warn(`[SignalR] ${call.method} failed:`, err)
        }
      }
    })
  }

  private notifyListeners(event: MaintenanceEvent) {
    this.eventListeners.forEach(listener => {
      try {
        listener(event)
      } catch (e) {
        console.error('Error in maintenance event listener:', e)
      }
    })
  }

  private normalizeTicket(raw: any): MaintenanceTicket {
    return {
      id: raw.id || raw.Id,
      ticketNumber: backendTicketNumber(raw),
      stationId: raw.stationId || raw.machineId || raw.MachineId,
      stationName: raw.stationName || raw.machine?.name || raw.machine?.customIdentifier || raw.stationId || 'Production Station',
      machineType: raw.machineType || raw.MachineType,
      groupId: raw.groupId || raw.GroupId,
      controllerId: raw.controllerId || raw.clientPcId || raw.ClientPcId,
      controllerName: raw.controllerName || raw.clientPc?.hostname || raw.clientPc?.name,
      title: raw.title || raw.Title || 'Maintenance Incident',
      description: raw.description || raw.Description || '',
      status: (raw.status || raw.Status || 'Open') as TicketStatus,
      priority: (raw.priority || raw.Priority || 'Medium') as TicketPriority,
      category: raw.category || raw.Category,
      errorGroup: raw.errorGroup || raw.ErrorGroup,
      errorCode: raw.errorCode || raw.ErrorCode,
      tags: Array.isArray(raw.tags) ? raw.tags : [],
      fbState: raw.fbState,
      sfc: raw.sfc || raw.Sfc,
      cameraInspection: raw.cameraInspection,
      telemetrySnapshot: parseJsonColumn(raw.telemetrySnapshot ?? raw.TelemetrySnapshot, undefined),
      ...machineAlarmFields(raw),
      // Numeric on the wire (Heimdall.Contracts.Enums), names from the BFF.
      pendingReason: pendingReasonName(raw.pendingReason ?? raw.PendingReason) as MaintenanceTicket['pendingReason'],
      escalationHandoverState: escalationHandoverStateName(raw.escalationHandoverState ?? raw.EscalationHandoverState),
      pendingDetails: raw.pendingDetails || raw.PendingDetails || null,
      isEscalated: Boolean(raw.isEscalated ?? raw.IsEscalated ?? false),
      escalationLevel: Number(raw.escalationLevel ?? raw.EscalationLevel ?? 0) || 0,
      escalationReason: raw.escalationReason || raw.EscalationReason || null,
      escalatedAt: raw.escalatedAt || raw.EscalatedAt || null,
      escalatedBy: raw.escalatedBy || raw.EscalatedBy || null,
      escalationClosedAt: raw.escalationClosedAt || raw.EscalationClosedAt || null,
      escalationClosedBy: raw.escalationClosedBy || raw.EscalationClosedBy || null,
      reportedByUserId: raw.reportedByUserId || raw.createdBy,
      reportedByUserName: raw.reportedByUserName || raw.createdBy || 'Floor Operator',
      assignedTechnicianId: raw.assignedTechnicianId || raw.assignedTo,
      assignedTechnicianName: raw.assignedTechnicianName || raw.assignedTo || 'Unassigned',
      createdAt: raw.createdAt || raw.CreatedAt || new Date().toISOString(),
      updatedAt: raw.updatedAt || raw.UpdatedAt || new Date().toISOString(),
      slaDueAt: raw.slaDueAt || raw.sla_due_at,
      resolvedAt: raw.resolvedAt || raw.ResolvedAt,
      comments: (raw.comments || []).map((c: any) => ({
        id: c.id || c.Id,
        ticketId: c.maintenanceTicketId || c.ticketId || raw.id,
        authorUserId: c.authorUserId || c.author,
        authorName: c.authorName || c.author || 'User',
        content: c.content || c.Content || '',
        createdAt: c.createdAt || c.CreatedAt || new Date().toISOString()
      })),
      attachments: (raw.attachments || []).map((a: any) => ({
        id: a.id || a.Id,
        ticketId: a.maintenanceTicketId || a.ticketId || raw.id,
        fileName: a.fileName || a.FileName || 'attachment',
        contentType: a.contentType || a.ContentType || 'application/octet-stream',
        fileSize: a.fileSizeBytes || a.fileSize || 0,
        uploadedAt: a.uploadedAt || a.UploadedAt || new Date().toISOString()
      })),
      metadata: raw.metadata || raw.Metadata,
      // Only when present (the BFF list, the backend's link notifications): a live update without it keeps the count.
      ...(blockingTaskCountOf(raw) !== undefined ? { blockingTaskCount: blockingTaskCountOf(raw) } : {})
    }
  }

  public async getTickets(filter?: TicketFilter): Promise<MaintenanceTicket[]> {
    const params = new URLSearchParams()
    if (filter?.status && filter.status !== 'all') params.set('status', filter.status)
    if (filter?.priority && filter.priority !== 'all') params.set('priority', filter.priority)
    if (filter?.query) params.set('query', filter.query)
    if (filter?.stationId) params.set('stationId', filter.stationId)
    if (filter?.controllerId) params.set('controllerId', filter.controllerId)
    if (filter?.sortBy) params.set('sortBy', filter.sortBy)

    const queryString = params.toString() ? `?${params.toString()}` : ''
    let rawList: any[] = []

    try {
      const res = await $fetch<any>(`/api/tickets${queryString}`)
      if (res) {
        if (Array.isArray(res)) {
          rawList = res
        } else if (Array.isArray(res.tickets)) {
          rawList = res.tickets
        }
      }
    } catch {
      // Fall through to the next source below (proxy / local fallback).
    }

    // Fallback to proxy if BFF returned empty or in test environment
    if (!rawList || rawList.length === 0) {
      try {
        const proxyRes = await $fetch<any[]>(`/api/proxy/MaintenanceTicket${queryString}`)
        if (proxyRes && Array.isArray(proxyRes) && proxyRes.length > 0) {
          rawList = proxyRes
        }
      } catch {
        // Fall through to the next source below (proxy / local fallback).
      }
    }

    return (rawList || []).map(t => this.normalizeTicket(t))
  }

  public async getTicketById(id: string): Promise<MaintenanceTicket | null> {
    try {
      const res = await $fetch<any>(`/api/tickets/${id}`)
      const raw = res?.ticket || res
      if (raw && (raw.id || raw.ticketNumber)) return this.normalizeTicket(raw)
    } catch {
      // Fall through to the next source below (proxy / local fallback).
    }

    try {
      const raw = await $fetch<any>(`/api/proxy/MaintenanceTicket/${id}`)
      return raw ? this.normalizeTicket(raw) : null
    } catch {
      return null
    }
  }

  public async createTicket(input: CreateTicketInput): Promise<MaintenanceTicket> {
    const payload = {
      title: input.title,
      description: input.description,
      stationId: input.stationId,
      stationName: input.stationName,
      controllerId: input.controllerId,
      priority: input.priority,
      status: 'Open',
      assignedTechnicianName: input.assignedTechnicianName
    }

    // The BFF creates the ticket in the backend as the caller. A refusal (400: unknown assignee, or a
    // machine / client PC that is unknown or another organisation's; 403) is thrown to the caller with
    // the backend's message: no second attempt through another route, no local copy.
    const res = await $fetch<any>('/api/tickets', {
      method: 'POST',
      body: payload
    })
    const created: any = res?.ticket || res

    const normalized = this.normalizeTicket(created)
    this.notifyListeners({
      type: 'TicketCreated',
      ticket: normalized,
      ticketId: normalized.id,
      timestamp: new Date().toISOString()
    })
    return normalized
  }

  public async updateTicket(id: string, updates: Partial<MaintenanceTicket>): Promise<MaintenanceTicket> {
    const payload: any = { id, ...updates }
    // A refused edit is thrown (the BFF writes the backend first and keeps no local copy).
    await $fetch(ticketApiPath(id), {
      method: 'PATCH',
      body: payload
    })

    const updated = await this.getTicketById(id)
    if (updated) {
      this.notifyListeners({
        type: 'TicketUpdated',
        ticket: updated,
        ticketId: id,
        timestamp: new Date().toISOString()
      })
      return updated
    }
    return { id, ...updates } as MaintenanceTicket
  }

  public async updateTicketStatus(id: string, status: TicketStatus, technicianName?: string, extra?: Record<string, any>): Promise<MaintenanceTicket> {
    const body: any = { status, ...extra }
    if (technicianName) body.assignedTechnicianName = technicianName

    // A refused status change is thrown, not retried elsewhere and not shown as done.
    await $fetch(ticketApiPath(id), {
      method: 'PATCH',
      body
    })

    this.notifyListeners({
      type: 'StatusChanged',
      ticketId: id,
      status,
      timestamp: new Date().toISOString()
    })

    const updated = await this.getTicketById(id)
    return updated || ({ id, status, assignedTechnicianName: technicianName, ...extra } as MaintenanceTicket)
  }

  public async setPending(id: string, reason: PendingReason, details?: string): Promise<MaintenanceTicket> {
    return this.updateTicketStatus(id, 'Pending', undefined, { pendingReason: reason, pendingDetails: details })
  }

  public async escalate(
    id: string,
    reason: string,
    escalatedBy: string,
    handoverState: EscalationHandoverState = 'Notification',
    target?: string
  ): Promise<MaintenanceTicket> {
    const payload = {
      isEscalated: true,
      escalationReason: reason,
      escalatedBy,
      escalationHandoverState: handoverState,
      escalationTarget: target || 'DedicatedEngineer',
      escalatedAt: new Date().toISOString()
    }
    return this.updateTicket(id, payload)
  }

  public async resolveEscalation(id: string, resolvedBy: string): Promise<MaintenanceTicket> {
    const payload = {
      isEscalated: false,
      escalationReason: null,
      escalationClosedBy: resolvedBy,
      escalationClosedAt: new Date().toISOString()
    }
    return this.updateTicket(id, payload)
  }

  public async reserveTicket(id: string, technicianName: string): Promise<MaintenanceTicket> {
    try {
      const res = await $fetch<any>(`/api/tickets/${id}/reserve`, {
        method: 'POST',
        body: { technician: technicianName }
      })
      if (res?.ticket) return this.normalizeTicket(res.ticket)
    } catch {
      // Fall through to the next source below (proxy / local fallback).
    }
    return this.updateTicket(id, {
      reservedBy: technicianName,
      assignedTechnicianName: technicianName
    })
  }

  public async qrPickup(id: string, technicianName?: string): Promise<MaintenanceTicket> {
    try {
      const res = await $fetch<any>(`/api/tickets/${id}/qr-pickup`, {
        method: 'POST',
        body: { technician: technicianName }
      })
      if (res?.ticket) return this.normalizeTicket(res.ticket)
    } catch {
      // Fall through to the next source below (proxy / local fallback).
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
    try {
      const res = await $fetch<any>(`/api/tickets/${id}`, {
        method: 'PATCH',
        body: { ...updates, editorName, changeReason: reason }
      })
      if (res?.ticket) return this.normalizeTicket(res.ticket)
    } catch {
      // Fall through to the next source below (proxy / local fallback).
    }
    return this.updateTicket(id, updates)
  }

  public async getStoppageStats(): Promise<any> {
    return await $fetch<any>('/api/tickets/stoppage-stats')
  }

  public async addComment(ticketId: string, authorName: string, content: string): Promise<TicketComment> {
    let comment: TicketComment | null = null
    try {
      const res = await $fetch<any>(`/api/tickets/${ticketId}/comments`, {
        method: 'POST',
        body: { authorName, content }
      })
      if (res?.comment) {
        comment = {
          id: res.comment.id,
          ticketId,
          authorName: res.comment.authorName,
          content: res.comment.content,
          createdAt: res.comment.createdAt
        }
      }
    } catch {
      // Fall through to the next source below (proxy / local fallback).
    }

    if (!comment) {
      comment = {
        id: crypto.randomUUID ? crypto.randomUUID() : `c-${Date.now()}`,
        ticketId,
        authorName,
        content,
        createdAt: new Date().toISOString()
      }
    }

    this.notifyListeners({
      type: 'NewComment',
      ticketId,
      comment,
      timestamp: new Date().toISOString()
    })

    return comment
  }

  public async getMetrics(): Promise<TicketMetrics> {
    try {
      const res = await $fetch<any>('/api/tickets')
      if (res?.metrics && typeof res.metrics.totalTickets === 'number') {
        return res.metrics
      }
    } catch {
      // Fall through to the next source below (proxy / local fallback).
    }

    const tickets = await this.getTickets()
    const open = tickets.filter(t => t.status === 'Open').length
    const inProgress = tickets.filter(t => t.status === 'InProgress').length
    const pendingParts = tickets.filter(t => t.status === 'Pending').length
    const resolved = tickets.filter(t => t.status === 'Resolved').length
    const closed = tickets.filter(t => t.status === 'Closed').length
    const critical = tickets.filter(t => t.priority === 'Critical' && t.status !== 'Resolved' && t.status !== 'Closed').length
    
    const now = Date.now()
    const overdue = tickets.filter(t => t.slaDueAt && new Date(t.slaDueAt).getTime() < now && t.status !== 'Resolved' && t.status !== 'Closed').length

    return {
      totalTickets: tickets.length,
      openCount: open,
      inProgressCount: inProgress,
      pendingCount: pendingParts,
      resolvedCount: resolved,
      closedCount: closed,
      escalatedCount: tickets.filter(t => t.isEscalated && t.status !== 'Resolved' && t.status !== 'Closed').length,
      criticalCount: critical,
      overdueCount: overdue,
      // The backend's figure (fleet summary), applied by useMaintenance (utils/ticketSla.ts).
      slaCompliancePercent: null
    }
  }

  public subscribeToEvents(listener: (event: MaintenanceEvent) => void): () => void {
    this.eventListeners.add(listener)
    return () => {
      this.eventListeners.delete(listener)
    }
  }
}
