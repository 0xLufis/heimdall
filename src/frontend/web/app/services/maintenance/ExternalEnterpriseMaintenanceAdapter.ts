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
  EscalationHandoverState
} from '~/types/maintenance'

export interface EnterpriseCMMSConfig {
  systemType: 'SAP_PM' | 'JIRA_SERVICE_MANAGEMENT' | 'SERVICENOW' | 'MAXIMO' | 'CUSTOM'
  endpointUrl: string
  apiKey?: string
  plantId?: string
}

/**
 * Adapter template for integrating Heimdall with external enterprise CMMS/ERP maintenance systems.
 */
export class ExternalEnterpriseMaintenanceAdapter implements IMaintenanceService {
  private config: EnterpriseCMMSConfig

  constructor(config: EnterpriseCMMSConfig) {
    this.config = config
  }

  public async getTickets(_filter?: TicketFilter): Promise<MaintenanceTicket[]> {
    // Translates external enterprise work orders into Heimdall MaintenanceTicket contracts
    return []
  }

  public async getTicketById(_id: string): Promise<MaintenanceTicket | null> {
    return null
  }

  public async createTicket(input: CreateTicketInput): Promise<MaintenanceTicket> {
    // Maps CreateTicketInput to external CMMS format (e.g. SAP PM Notification / Work Order)
    return {
      id: `ext-${Date.now()}`,
      ticketNumber: `EXT-${Date.now().toString().slice(-6)}`,
      title: input.title,
      description: input.description,
      status: 'Open',
      priority: input.priority,
      createdAt: new Date().toISOString(),
      updatedAt: new Date().toISOString(),
      comments: [],
      attachments: []
    }
  }

  public async updateTicket(id: string, updates: Partial<MaintenanceTicket>): Promise<MaintenanceTicket> {
    return { id, ...updates } as MaintenanceTicket
  }

  public async updateTicketStatus(id: string, status: TicketStatus): Promise<MaintenanceTicket> {
    return { id, status } as MaintenanceTicket
  }

  // Workflow transitions map onto a plain work-order update until a concrete CMMS mapping exists.
  public async setPending(id: string, reason: PendingReason, details?: string): Promise<MaintenanceTicket> {
    return this.updateTicket(id, { status: 'Pending', pendingReason: reason, pendingDetails: details ?? null })
  }

  public async escalate(id: string, reason: string, escalatedBy: string, handoverState?: EscalationHandoverState, target?: string): Promise<MaintenanceTicket> {
    return this.updateTicket(id, {
      isEscalated: true,
      escalationReason: reason,
      escalatedBy,
      escalationHandoverState: handoverState,
      escalationTarget: target
    })
  }

  public async resolveEscalation(id: string, _resolvedBy: string): Promise<MaintenanceTicket> {
    return this.updateTicket(id, { isEscalated: false })
  }

  public async reserveTicket(ticketId: string, technicianName: string): Promise<MaintenanceTicket> {
    return this.updateTicket(ticketId, { reservedBy: technicianName })
  }

  public async qrPickup(ticketId: string, technicianName?: string): Promise<MaintenanceTicket> {
    return this.updateTicket(ticketId, { status: 'InProgress', assignedTechnicianName: technicianName })
  }

  public async editWithHistory(ticketId: string, updates: Partial<MaintenanceTicket>, _editorName: string, _reason?: string): Promise<MaintenanceTicket> {
    return this.updateTicket(ticketId, updates)
  }

  public async addComment(ticketId: string, authorName: string, content: string): Promise<TicketComment> {
    return {
      id: `c-${Date.now()}`,
      ticketId,
      authorName,
      content,
      createdAt: new Date().toISOString()
    }
  }

  public async getMetrics(): Promise<TicketMetrics> {
    return {
      totalTickets: 0,
      openCount: 0,
      inProgressCount: 0,
      pendingCount: 0,
      resolvedCount: 0,
      closedCount: 0,
      escalatedCount: 0,
      criticalCount: 0,
      overdueCount: 0,
      slaCompliancePercent: null // backend figure, applied by useMaintenance (utils/ticketSla.ts)
    }
  }

  public subscribeToEvents(_listener: (event: MaintenanceEvent) => void): () => void {
    return () => { }
  }
}
