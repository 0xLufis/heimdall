import { randomUUID } from 'node:crypto'
import { featureFlags } from './featureFlags'
import { ensureBetterAuthProfile } from './authProfiles'
import type { TicketTelemetryProbe } from '../../app/types/maintenance'
import { machineAlarmFields, parseJsonColumn, pickField as pick } from '../../app/utils/backendTicketFields'

export interface StateTransitionMeta {
  fromStatus: string
  toStatus: string
  reason?: string
  actor?: string
}

export interface TicketComment {
  id: string
  ticketId: string
  authorUserId: string
  authorName: string
  content: string
  createdAt: string
  transition?: StateTransitionMeta
  attachments?: TicketAttachment[]
}

export interface TicketAttachment {
  id: string
  ticketId: string
  commentId?: string
  fileName: string
  contentType: string
  fileSize: number
  uploadedAt: string
  url?: string
}

export type TicketStatus = 'Open' | 'InProgress' | 'Pending' | 'Resolved' | 'Closed'

export interface FunctionBlockState {
  blockName: string
  state: string
  subState?: string
  errorCode?: string
}

export interface TelemetrySnapshot {
  timestamp: string
  metrics: Record<string, string | number>
}

export interface TicketChangeRecord {
  id: string
  timestamp: string
  changedBy: string
  field: string
  oldValue?: any
  newValue?: any
  note?: string
}

export interface MaintenanceTicket {
  id: string
  ticketNumber: string
  stationId: string
  stationName: string
  machineType?: string
  /** Production line / machine group the station belongs to. */
  groupId?: string
  controllerId?: string
  controllerName?: string
  title: string
  description: string
  status: TicketStatus
  priority: 'Low' | 'Medium' | 'High' | 'Critical'
  category?: 'Prevention' | 'Error' | 'Improvement' | 'ETC' | string
  issueType?: 'Transient' | 'Maintenance' | 'Improvement' | 'Other'
  originatorType?: 'MachineAutomatic' | 'ScheduledMaintenance' | 'ManualUser'
  isLineStop?: boolean
  lineStopDurationMinutes?: number
  responsibleDepartment?: string
  externalOperatorId?: string
  externalOperatorName?: string
  startedAt?: string
  qrScannedAt?: string
  reactionTimeMinutes?: number
  reservedBy?: string
  errorGroup?: string
  errorCode?: string
  tags?: string[]
  fbState?: FunctionBlockState
  sfc?: string
  telemetrySnapshot?: TelemetrySnapshot | Record<string, any>
  targetComponentId?: string | null
  targetComponentBmk?: string | null
  alarmCode?: string | null
  plcErrorId?: string | null
  controllerSource?: string | null
  telemetryProbes?: TicketTelemetryProbe[]
  externalEscalationTarget?: string
  pendingReason?: string
  pendingReasons?: string[]
  pendingDetails?: string | null
  pendingAuthority?: string
  isEscalated?: boolean
  escalationReason?: string | null
  escalationTarget?: 'DedicatedEngineer' | 'Management' | string | null
  escalationHandoverState?: 'None' | 'Notification' | 'HandOff' | 'ParallelWork' | 'HandedOffToField' | null
  escalatedAt?: string | null
  escalatedBy?: string | null
  reportedByUserId: string
  reportedByUserName: string
  assignedTechnicianId?: string
  assignedTechnicianName?: string
  createdAt: string
  updatedAt: string
  slaDueAt: string
  resolvedAt?: string
  comments: TicketComment[]
  attachments: TicketAttachment[]
  changeHistory?: TicketChangeRecord[]
  metadata?: Record<string, any>
}

// ─── Store ────────────────────────────────────────────────────────────────────

// Starts empty: tickets come from the backend (GET /api/v1/tickets, filled by real use and by the
// fleet simulator's maintenance desk). The list caches them and holds BFF-only edits.
let ticketsInMemoryList: MaintenanceTicket[] = []


// ─── Settings ─────────────────────────────────────────────────────────────────

export interface TicketSettings {
  autoAssignTickets: boolean
  devTicketGenEnabled: boolean
}

let ticketSettings: TicketSettings = {
  autoAssignTickets: false,
  devTicketGenEnabled: featureFlags.enableDevFeatures
}

export function getTicketSettings(): TicketSettings {
  return ticketSettings
}

export function updateTicketSettings(updates: Partial<TicketSettings>): TicketSettings {
  ticketSettings = { ...ticketSettings, ...updates }
  return ticketSettings
}

// ─── Store Functions ──────────────────────────────────────────────────────────

export function getTicketsStore(): MaintenanceTicket[] {
  return ticketsInMemoryList
}

export const getTickets = getTicketsStore

export function addTicketToStore(ticket: MaintenanceTicket): MaintenanceTicket {
  // Guarantee reporter and assigned technician have Better-Auth user profiles
  if (ticket.reportedByUserId) {
    ensureBetterAuthProfile(ticket.reportedByUserId, {
      name: ticket.reportedByUserName,
      role: 'operator'
    }).catch(() => {})
  }
  if (ticket.assignedTechnicianId) {
    ensureBetterAuthProfile(ticket.assignedTechnicianId, {
      name: ticket.assignedTechnicianName,
      role: 'technician'
    }).catch(() => {})
  }
  ticketsInMemoryList.unshift(ticket)
  return ticket
}

/** Backend `TicketComment` rows ({ id, author, content, createdAt }) as BFF comments; BFF comments pass through. */
function mapBackendComments(ticketId: string, comments: unknown): TicketComment[] | undefined {
  if (!Array.isArray(comments)) return undefined
  return comments.map((c: any) => ({
    id: String(pick(c, 'id', 'Id') ?? randomUUID()),
    ticketId,
    authorUserId: String(pick(c, 'authorUserId') ?? ''),
    authorName: String(pick(c, 'authorName', 'author', 'Author') ?? ''),
    content: String(pick(c, 'content', 'Content') ?? ''),
    createdAt: String(pick(c, 'createdAt', 'CreatedAt') ?? new Date().toISOString()),
    ...(c?.transition ? { transition: c.transition } : {}),
    ...(Array.isArray(c?.attachments) ? { attachments: c.attachments } : {})
  }))
}

/**
 * A backend `MaintenanceTicket` (camelCase or PascalCase JSON) in the BFF store's shape. The JSON
 * string columns (`changeHistory`, `telemetrySnapshot`, `telemetryProbesJson`) are parsed.
 */
export function mapBackendTicketToStore(t: any): MaintenanceTicket {
  const id = t.id || t.Id
  return {
    id,
    ticketNumber: t.ticketNumber || t.TicketNumber || `TKT-${(t.id || t.Id || '').substring(0, 8).toUpperCase()}`,
    stationId: t.machineId || t.stationId || t.MachineId || '',
    stationName: t.machine?.name || t.machine?.customIdentifier || t.stationName || '',
    machineType: t.machineType || t.MachineType,
    groupId: t.groupId || t.GroupId,
    controllerId: t.clientPcId || t.controllerId || t.ClientPcId,
    controllerName: t.clientPc?.hostname || t.controllerName,
    title: t.title || t.Title || '',
    description: t.description || t.Description || '',
    status: t.status || t.Status || 'Open',
    priority: t.priority || t.Priority || 'Medium',
    category: t.category || t.Category,
    issueType: t.issueType || t.IssueType || 'Maintenance',
    originatorType: t.originatorType || t.OriginatorType || 'ManualUser',
    isLineStop: Boolean(t.isLineStop ?? t.IsLineStop ?? false),
    lineStopDurationMinutes: t.lineStopDurationMinutes ?? t.LineStopDurationMinutes ?? (Boolean(t.isLineStop ?? t.IsLineStop) ? 0 : null),
    responsibleDepartment: t.responsibleDepartment || t.ResponsibleDepartment || 'Assy',
    externalOperatorId: t.externalOperatorId || t.ExternalOperatorId || null,
    externalOperatorName: t.externalOperatorName || t.ExternalOperatorName || null,
    startedAt: t.startedAt || t.StartedAt || null,
    qrScannedAt: t.qrScannedAt || t.QrScannedAt || null,
    reactionTimeMinutes: t.reactionTimeMinutes ?? t.ReactionTimeMinutes ?? null,
    reservedBy: t.reservedBy || t.ReservedBy || null,
    errorGroup: t.errorGroup || t.ErrorGroup,
    errorCode: t.errorCode || t.ErrorCode,
    tags: Array.isArray(t.tags) ? t.tags : (typeof t.tags === 'string' ? t.tags.split(',').map((s: string) => s.trim()).filter(Boolean) : []),
    sfc: t.sfc || t.Sfc,
    pendingReason: pendingReasonName(t.pendingReason ?? t.PendingReason),
    pendingDetails: t.pendingDetails || t.PendingDetails || null,
    isEscalated: Boolean(t.isEscalated ?? t.IsEscalated ?? false),
    escalationReason: t.escalationReason || t.EscalationReason || null,
    escalationTarget: t.escalationTarget || t.EscalationTarget || null,
    escalationHandoverState: escalationHandoverStateName(t.escalationHandoverState ?? t.EscalationHandoverState),
    escalatedAt: t.escalatedAt || t.EscalatedAt || null,
    escalatedBy: t.escalatedBy || t.EscalatedBy || null,
    telemetrySnapshot: parseJsonColumn(pick(t, 'telemetrySnapshot', 'TelemetrySnapshot'), null as any),
    ...machineAlarmFields(t),
    reportedByUserId: t.reportedByUserId || t.createdBy || t.CreatedBy || '',
    reportedByUserName: t.reportedByUserName || t.createdBy || t.CreatedBy || 'Operator',
    assignedTechnicianId: t.assignedTechnicianId || t.assignedTo || t.AssignedTo || '',
    assignedTechnicianName: t.assignedTechnicianName || t.assignedTo || t.AssignedTo || 'Unassigned',
    createdAt: t.createdAt || t.CreatedAt || new Date().toISOString(),
    updatedAt: t.updatedAt || t.UpdatedAt || new Date().toISOString(),
    slaDueAt: t.slaDueAt || t.SlaDueAt || null,
    resolvedAt: t.resolvedAt || t.ResolvedAt || null,
    comments: mapBackendComments(id, pick(t, 'comments', 'Comments')) ?? [],
    attachments: t.attachments ?? [],
    changeHistory: parseJsonColumn<TicketChangeRecord[]>(pick(t, 'changeHistory', 'ChangeHistory'), [])
  }
}

/**
 * Caches a ticket. Backend list / update responses usually carry no comments, attachments or
 * history; an empty list there keeps the cached one instead of wiping it.
 */
export function upsertTicketInStore(ticket: MaintenanceTicket): MaintenanceTicket {
  const idx = ticketsInMemoryList.findIndex(t => t.id === ticket.id || (ticket.ticketNumber && t.ticketNumber === ticket.ticketNumber))
  const existing = idx !== -1 ? ticketsInMemoryList[idx] : undefined
  if (existing) {
    const keep = <T>(incoming: T[] | undefined, cached: T[] | undefined): T[] =>
      incoming && incoming.length > 0 ? incoming : (cached ?? incoming ?? [])
    const merged: MaintenanceTicket = {
      ...existing,
      ...ticket,
      comments: keep(ticket.comments, existing.comments),
      attachments: keep(ticket.attachments, existing.attachments),
      changeHistory: keep(ticket.changeHistory, existing.changeHistory)
    }
    ticketsInMemoryList[idx] = merged
    return merged
  } else {
    ticketsInMemoryList.unshift(ticket)
    return ticket
  }
}

export function upsertTicketsInStore(tickets: MaintenanceTicket[]): void {
  for (const t of tickets) {
    upsertTicketInStore(t)
  }
}

// App.Contracts.Enums.EscalationHandoverState travels as a number: the backend has no string-enum
// converter, so "None" / "HandOff" made every ticket update and escalation fail with 400.
const ESCALATION_HANDOVER_STATES = ['None', 'Notification', 'HandOff', 'ParallelWork', 'HandedOffToField']

/** The backend's numeric EscalationHandoverState for a name or number from the BFF store. */
export function escalationHandoverStateNumber(value: unknown, fallback = 0): number {
  if (typeof value === 'number' && Number.isInteger(value) && value >= 0 && value < ESCALATION_HANDOVER_STATES.length) return value
  const index = ESCALATION_HANDOVER_STATES.indexOf(String(value ?? ''))
  return index >= 0 ? index : fallback
}

/**
 * The BFF store's name for the backend's numeric EscalationHandoverState (or a name). `None` (0) and
 * unknown values read as `null`, as before, so an escalation without a handover state still
 * defaults to `Notification`.
 */
export function escalationHandoverStateName(value: unknown): MaintenanceTicket['escalationHandoverState'] {
  if (value === null || value === undefined || value === '') return null
  const index = escalationHandoverStateNumber(value, -1)
  return index > 0 ? (ESCALATION_HANDOVER_STATES[index] as MaintenanceTicket['escalationHandoverState']) : null
}

// App.Contracts.Enums.PendingReason, also numeric on the wire.
const PENDING_REASONS = ['None', 'Parts', 'ExternalOk', 'Action', 'SignOff', 'Custom']
const PENDING_REASON_CUSTOM = 5

/**
 * The backend's numeric PendingReason. Reasons the backend does not know (BFF-only ones such as
 * `Retracted`) travel as `Custom`; empty values as `None`.
 */
export function pendingReasonNumber(value: unknown): number {
  if (typeof value === 'number' && Number.isInteger(value) && value >= 0 && value < PENDING_REASONS.length) return value
  const text = String(value ?? '').trim()
  if (!text) return 0
  const index = PENDING_REASONS.findIndex(r => r.toLowerCase() === text.toLowerCase())
  return index >= 0 ? index : PENDING_REASON_CUSTOM
}

/** The BFF store's name for the backend's numeric PendingReason (names pass through). */
export function pendingReasonName(value: unknown): string {
  if (typeof value === 'number') return PENDING_REASONS[value] ?? 'None'
  const text = String(value ?? '').trim()
  return text || 'None'
}

const GUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

export function isGuid(value: unknown): value is string {
  return typeof value === 'string' && GUID_RE.test(value)
}

/**
 * The backend's `MaintenanceTicket` (App.Shared.Entities) body for a BFF ticket: numeric enums,
 * `Guid?` references only when they are GUIDs (station custom identifiers stay BFF-side), tags as
 * the comma-separated string the entity stores, and no BFF-only fields (ticket number, SLA,
 * comments, attachments, change history) that the backend would fail to bind. The id is left
 * out unless it is a GUID, so a create lets the backend assign one.
 */
export function toBackendTicketPayload(t: Partial<MaintenanceTicket>): Record<string, unknown> {
  const payload: Record<string, unknown> = {
    title: t.title,
    description: t.description,
    status: t.status || 'Open',
    priority: t.priority || 'Medium',
    pendingReason: pendingReasonNumber(t.pendingReason),
    pendingDetails: t.pendingDetails ?? null,
    isEscalated: Boolean(t.isEscalated),
    escalationReason: t.escalationReason ?? null,
    escalationTarget: t.escalationTarget ?? null,
    escalationHandoverState: escalationHandoverStateNumber(t.escalationHandoverState, 0),
    escalatedBy: t.escalatedBy ?? null,
    escalatedAt: t.escalatedAt ?? null,
    isLineStop: Boolean(t.isLineStop),
    lineStopDurationMinutes: t.lineStopDurationMinutes ?? (t.isLineStop ? 0 : null),
    responsibleDepartment: t.responsibleDepartment ?? null,
    originatorType: t.originatorType || 'ManualUser',
    issueType: t.issueType || 'Maintenance',
    externalOperatorId: t.externalOperatorId ?? null,
    externalOperatorName: t.externalOperatorName ?? null,
    startedAt: t.startedAt ?? null,
    qrScannedAt: t.qrScannedAt ?? null,
    reactionTimeMinutes: t.reactionTimeMinutes ?? null,
    reservedBy: t.reservedBy ?? null,
    tags: Array.isArray(t.tags) && t.tags.length > 0 ? t.tags.join(',') : null,
    machineId: isGuid(t.stationId) ? t.stationId : null,
    clientPcId: isGuid(t.controllerId) ? t.controllerId : null,
    targetComponentId: isGuid(t.targetComponentId) ? t.targetComponentId : null,
    targetComponentBmk: t.targetComponentBmk ?? null,
    alarmCode: t.alarmCode ?? null,
    controllerSource: t.controllerSource ?? null,
    createdBy: t.reportedByUserName || t.reportedByUserId || null,
    assignedTo: t.assignedTechnicianName || null
  }
  // The entity stores the snapshot as a JSON string; only a snapshot the caller actually sent.
  if (t.telemetrySnapshot !== undefined && t.telemetrySnapshot !== null) {
    payload.telemetrySnapshot = typeof t.telemetrySnapshot === 'string' ? t.telemetrySnapshot : JSON.stringify(t.telemetrySnapshot)
  }
  if (isGuid(t.id)) payload.id = t.id
  return payload
}

/** Loads a ticket from the backend as the caller (`headers` from `backendAuthHeaders`) and caches it. */
export async function fetchAndCacheBackendTicket(id: string, headers: Record<string, string> = {}): Promise<MaintenanceTicket | undefined> {
  const existing = findTicketById(id)
  if (existing) return existing

  const backendBase = process.env.BACKEND_API_URL || 'http://localhost:5099'
  try {
    const raw = await $fetch<any>(`${backendBase}/api/v1/tickets/${id}`, { headers })
    if (raw && (raw.id || raw.Id)) {
      const mapped = mapBackendTicketToStore(raw)
      return upsertTicketInStore(mapped)
    }
  } catch {
    // If 5099 failed, try 5001 fallback
    try {
      const raw = await $fetch<any>(`http://localhost:5001/api/v1/tickets/${id}`, { headers })
      if (raw && (raw.id || raw.Id)) {
        const mapped = mapBackendTicketToStore(raw)
        return upsertTicketInStore(mapped)
      }
    } catch {}
  }
  return undefined
}

export function findTicketById(id: string): MaintenanceTicket | undefined {
  return ticketsInMemoryList.find(t => t.id === id || t.ticketNumber === id)
}

export function updateTicketInStore(
  id: string,
  updates: Partial<MaintenanceTicket>
): MaintenanceTicket | undefined {
  const ticket = findTicketById(id)
  if (!ticket) return undefined

  const oldStatus = ticket.status
  Object.assign(ticket, updates, { updatedAt: new Date().toISOString() })

  if (updates.status === 'Resolved' && !ticket.resolvedAt) {
    ticket.resolvedAt = new Date().toISOString()
  }

  // Auto-append system comment on status change
  if (updates.status && updates.status !== oldStatus) {
    const sysComment: TicketComment = {
      id: randomUUID(),
      ticketId: ticket.id,
      authorUserId: 'system',
      authorName: 'System',
      content: '',
      transition: {
        fromStatus: oldStatus,
        toStatus: updates.status,
        actor: 'System'
      },
      createdAt: new Date().toISOString(),
      attachments: []
    }
    ticket.comments.push(sysComment)
  }

  return ticket
}

/** Update ticket status with an explicit actor label, auto-appending a system comment. */
export function updateTicketStatus(
  id: string,
  newStatus: TicketStatus,
  actor: string = 'System'
): MaintenanceTicket | undefined {
  const ticket = findTicketById(id)
  if (!ticket) return undefined

  const oldStatus = ticket.status
  if (oldStatus === newStatus) return ticket

  ticket.status = newStatus
  ticket.updatedAt = new Date().toISOString()

  if (newStatus === 'Resolved' && !ticket.resolvedAt) {
    ticket.resolvedAt = new Date().toISOString()
  }

  const sysComment: TicketComment = {
    id: crypto.randomUUID(),
    ticketId: ticket.id,
    authorUserId: 'system',
    authorName: 'System',
    content: '',
    transition: { fromStatus: oldStatus, toStatus: newStatus, actor },
    createdAt: new Date().toISOString(),
    attachments: []
  }
  ticket.comments.push(sysComment)

  return ticket
}

/**
 * Appends a comment to a ticket. `id`, `ticketId` and `createdAt` are filled in when the caller
 * (e.g. the machine auto-close path) does not supply them.
 */
export function addCommentToTicket(
  ticketId: string,
  input: Omit<TicketComment, 'id' | 'ticketId' | 'createdAt'> & Partial<Pick<TicketComment, 'id' | 'ticketId' | 'createdAt'>>
): TicketComment | undefined {
  const ticket = findTicketById(ticketId)
  if (!ticket) return undefined
  const comment: TicketComment = {
    ...input,
    id: input.id || randomUUID(),
    ticketId: ticket.id,
    createdAt: input.createdAt || new Date().toISOString()
  }
  if (comment.authorUserId) {
    ensureBetterAuthProfile(comment.authorUserId, {
      name: comment.authorName,
      role: 'technician'
    }).catch(() => {})
  }
  ticket.comments.push(comment)
  ticket.updatedAt = new Date().toISOString()
  return comment
}

export function addAttachmentToTicket(
  ticketId: string,
  attachment: Omit<TicketAttachment, 'id' | 'ticketId' | 'uploadedAt'> & { id?: string },
  commentId?: string
): TicketAttachment | undefined {
  const ticket = findTicketById(ticketId)
  if (!ticket) return undefined

  const fullAttachment: TicketAttachment = {
    id: attachment.id || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `att-${Date.now()}`),
    ticketId,
    commentId,
    fileName: attachment.fileName,
    contentType: attachment.contentType,
    fileSize: attachment.fileSize,
    uploadedAt: new Date().toISOString(),
    url: attachment.url || ''
  }

  ticket.attachments.push(fullAttachment)

  if (commentId) {
    const comment = ticket.comments.find(c => c.id === commentId)
    if (comment) {
      if (!comment.attachments) comment.attachments = []
      comment.attachments.push(fullAttachment)
    }
  }

  ticket.updatedAt = new Date().toISOString()
  return fullAttachment
}

export function reserveTicketInStore(
  ticketId: string,
  technicianName: string
): MaintenanceTicket | undefined {
  const ticket = findTicketById(ticketId)
  if (!ticket) return undefined

  ticket.reservedBy = technicianName
  ticket.assignedTechnicianName = technicianName
  ticket.updatedAt = new Date().toISOString()
  return ticket
}

export function qrPickupTicketInStore(
  ticketId: string,
  technicianName?: string
): MaintenanceTicket | undefined {
  const ticket = findTicketById(ticketId)
  if (!ticket) return undefined

  const now = new Date()
  ticket.qrScannedAt = now.toISOString()
  ticket.startedAt = now.toISOString()
  ticket.status = 'InProgress'
  if (technicianName) {
    ticket.assignedTechnicianName = technicianName
    ticket.reservedBy = technicianName
  }
  const createdMs = new Date(ticket.createdAt).getTime()
  if (!isNaN(createdMs) && createdMs > 0) {
    ticket.reactionTimeMinutes = Math.max(0, Math.round(((now.getTime() - createdMs) / 60000) * 10) / 10)
  }
  ticket.updatedAt = now.toISOString()
  return ticket
}

export function editTicketWithHistoryInStore(
  ticketId: string,
  updates: Partial<MaintenanceTicket>,
  editorName: string,
  reason?: string
): MaintenanceTicket | undefined {
  const ticket = findTicketById(ticketId)
  if (!ticket) return undefined

  if (!ticket.changeHistory) ticket.changeHistory = []

  const now = new Date().toISOString()
  const trackedFields = [
    'title', 'description', 'responsibleDepartment', 'priority', 'status',
    'isLineStop', 'lineStopDurationMinutes', 'createdAt', 'tags', 'pendingReason', 'pendingDetails'
  ] as const

  for (const field of trackedFields) {
    if (field in updates && (updates as any)[field] !== (ticket as any)[field]) {
      ticket.changeHistory.push({
        id: typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `chg-${Date.now()}-${Math.random()}`,
        timestamp: now,
        changedBy: editorName,
        field,
        oldValue: (ticket as any)[field],
        newValue: (updates as any)[field],
        note: reason
      })
    }
  }

  Object.assign(ticket, updates, { updatedAt: now })
  return ticket
}

export function autoCloseTicketInStore(
  ticketId: string,
  details?: { machineId?: string; controllerId?: string; clearedReason?: string; resolutionNotes?: string }
): MaintenanceTicket | undefined {
  const ticket = findTicketById(ticketId)
  if (!ticket) return undefined

  const now = new Date().toISOString()
  const prevStatus = ticket.status
  ticket.status = 'Closed'
  ticket.resolvedAt = now
  ticket.updatedAt = now
  if (ticket.isLineStop) {
    ticket.isLineStop = false
  }

  const reason = details?.clearedReason || 'Machine alarm / PLC condition cleared automatically'
  const actor = details?.controllerId || details?.machineId || 'Machine PLC'

  if (!ticket.changeHistory) ticket.changeHistory = []
  ticket.changeHistory.push({
    id: typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `chg-${Date.now()}-${Math.random()}`,
    timestamp: now,
    changedBy: actor,
    field: 'status',
    oldValue: prevStatus,
    newValue: 'Closed',
    note: `Auto-closed by machine: ${reason}`
  })

  addCommentToTicket(ticketId, {
    authorUserId: 'system-plc-autoclose',
    authorName: actor,
    content: details?.resolutionNotes || `Ticket automatically closed by controller. Fault condition cleared: ${reason}`,
    transition: {
      fromStatus: prevStatus,
      toStatus: 'Closed',
      reason,
      actor
    }
  })

  return ticket
}

export function retractTicketInStore(
  ticketId: string,
  retractedBy: string,
  reason?: string
): MaintenanceTicket | undefined {
  const ticket = findTicketById(ticketId)
  if (!ticket) return undefined

  const now = new Date().toISOString()
  const prevStatus = ticket.status
  ticket.status = 'Closed'
  ticket.pendingReason = 'Retracted'
  ticket.pendingReasons = ['Retracted']
  ticket.updatedAt = now

  if (!ticket.changeHistory) ticket.changeHistory = []
  ticket.changeHistory.push({
    id: typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `chg-${Date.now()}-${Math.random()}`,
    timestamp: now,
    changedBy: retractedBy,
    field: 'status',
    oldValue: prevStatus,
    newValue: 'Closed',
    note: `Ticket retracted: ${reason || 'Retracted from workstation kiosk'}`
  })

  addCommentToTicket(ticketId, {
    authorUserId: 'terminal-retract',
    authorName: retractedBy,
    content: `Ticket retracted by ${retractedBy}. ${reason ? `Reason: ${reason}` : ''}`,
    transition: {
      fromStatus: prevStatus,
      toStatus: 'Closed',
      reason: reason || 'Retracted from workstation kiosk',
      actor: retractedBy
    }
  })

  return ticket
}

export function getStoppageStatsFromStore() {
  const allTickets = getTicketsStore()
  const oneWeekAgo = Date.now() - 7 * 24 * 3600 * 1000
  const weeklyLineStopTickets = allTickets.filter(
    t => t.isLineStop && new Date(t.createdAt).getTime() >= oneWeekAgo
  )

  const totalStoppageMinutesThisWeek = weeklyLineStopTickets.reduce(
    (acc, t) => acc + (t.lineStopDurationMinutes || 0), 0
  )

  const depMap: Record<string, { stoppageMinutes: number; incidentCount: number }> = {}
  for (const t of weeklyLineStopTickets) {
    const dep = t.responsibleDepartment || 'Unassigned'
    if (!depMap[dep]) depMap[dep] = { stoppageMinutes: 0, incidentCount: 0 }
    depMap[dep].stoppageMinutes += t.lineStopDurationMinutes || 0
    depMap[dep].incidentCount += 1
  }

  const departmentBreakdown = Object.entries(depMap)
    .map(([department, data]) => ({
      department,
      stoppageMinutes: data.stoppageMinutes,
      incidentCount: data.incidentCount
    }))
    .sort((a, b) => b.stoppageMinutes - a.stoppageMinutes)

  const machineMap: Record<string, { totalStoppageMinutes: number; incidentCount: number }> = {}
  for (const t of weeklyLineStopTickets) {
    const m = t.stationName || t.stationId || 'Unknown Machine'
    if (!machineMap[m]) machineMap[m] = { totalStoppageMinutes: 0, incidentCount: 0 }
    machineMap[m].totalStoppageMinutes += t.lineStopDurationMinutes || 0
    machineMap[m].incidentCount += 1
  }

  const topWorstMachines = Object.entries(machineMap)
    .map(([machineName, data]) => ({
      machineName,
      totalStoppageMinutes: data.totalStoppageMinutes,
      incidentCount: data.incidentCount
    }))
    .sort((a, b) => b.totalStoppageMinutes - a.totalStoppageMinutes)
    .slice(0, 5)

  return {
    totalStoppageMinutesThisWeek,
    totalLineStopIncidents: weeklyLineStopTickets.length,
    departmentBreakdown,
    topWorstMachines
  }
}

export const ticketsStore = {
  getTickets: getTicketsStore,
  getAllTickets: getTicketsStore,
  getTicketsStore,
  addTicketToStore,
  upsertTicketInStore,
  upsertTicketsInStore,
  fetchAndCacheBackendTicket,
  findTicketById,
  updateTicketInStore,
  updateTicketStatus,
  addCommentToTicket,
  addAttachmentToTicket,
  reserveTicketInStore,
  qrPickupTicketInStore,
  editTicketWithHistoryInStore,
  autoCloseTicketInStore,
  retractTicketInStore,
  getStoppageStatsFromStore
}


