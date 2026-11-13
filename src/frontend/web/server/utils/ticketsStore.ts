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
  /**
   * Organisation the ticket belongs to, as the backend's tenant filter sees it: `null` is a global
   * ticket (visible to every organisation, like an organisation-less backend row),
   * {@link UNASSIGNED_ORGANIZATION} a BFF ticket whose organisation is unknown (platform
   * administrators only). Set by the store, never from a request body.
   */
  organizationId?: string | null
}

// ─── Tenancy ──────────────────────────────────────────────────────────────────

/**
 * Organisation of BFF-created tickets whose organisation is not known (a token-authenticated kiosk
 * at a station without an organisation, an automation audit ticket for a global mapping). It
 * matches no real organisation, so only unscoped callers (platform administrators) see them: an
 * unknown organisation fails closed instead of becoming a global ticket.
 */
export const UNASSIGNED_ORGANIZATION = '__heimdall_unassigned__'

/**
 * Whose tickets a request may see, mirroring the backend's TenantScopeMiddleware: platform
 * administrators are unscoped; everyone else sees their organisation's tickets plus global ones
 * (`organizationId` null); a caller without an organisation sees only global ones.
 */
export interface TicketScope {
  organizationId: string | null
  unscoped: boolean
}

/** Scope of system jobs that act on every organisation (readiness checks, tests). Never derive it from a request. */
export const SYSTEM_TICKET_SCOPE: Readonly<TicketScope> = Object.freeze({ organizationId: null, unscoped: true })

/** True when the ticket is inside the scope (see {@link TicketScope}). */
export function canSeeTicket(scope: TicketScope, ticket: Pick<MaintenanceTicket, 'organizationId'>): boolean {
  if (scope.unscoped) return true
  const organizationId = ticket.organizationId ?? null
  return organizationId === null || organizationId === scope.organizationId
}

// ─── Store ────────────────────────────────────────────────────────────────────

// Starts empty: tickets come from the backend (GET /api/v1/tickets, filled by real use and by the
// fleet simulator's maintenance desk). The cache holds what the backend has no column for
// (comments, attachments, change history, station names, SLA) and BFF-only tickets, partitioned by
// organisation: every lookup names a scope and only searches the partitions that scope may see.
const GLOBAL_PARTITION = ''
const ticketPartitions = new Map<string, Map<string, MaintenanceTicket>>()
/** Ticket id -> partition key, so an upsert that changes the organisation moves the ticket. */
const ticketPartitionIndex = new Map<string, string>()

function partitionKeyOf(ticket: Pick<MaintenanceTicket, 'organizationId'>): string {
  return ticket.organizationId ?? GLOBAL_PARTITION
}

function visiblePartitions(scope: TicketScope): Array<Map<string, MaintenanceTicket>> {
  if (scope.unscoped) return [...ticketPartitions.values()]
  const keys = scope.organizationId ? [GLOBAL_PARTITION, scope.organizationId] : [GLOBAL_PARTITION]
  return keys.map(k => ticketPartitions.get(k)).filter((p): p is Map<string, MaintenanceTicket> => Boolean(p))
}

function placeTicket(ticket: MaintenanceTicket): void {
  const key = partitionKeyOf(ticket)
  const previous = ticketPartitionIndex.get(ticket.id)
  if (previous !== undefined && previous !== key) ticketPartitions.get(previous)?.delete(ticket.id)
  let partition = ticketPartitions.get(key)
  if (!partition) {
    partition = new Map()
    ticketPartitions.set(key, partition)
  }
  partition.set(ticket.id, ticket)
  ticketPartitionIndex.set(ticket.id, key)
}

/** Newest first, like the list the UI shows before sorting. */
function byCreatedDesc(a: MaintenanceTicket, b: MaintenanceTicket): number {
  return new Date(b.createdAt).getTime() - new Date(a.createdAt).getTime()
}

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

/** The cached tickets the scope may see (BFF-only tickets and the last backend copies), newest first. */
export function listCachedTickets(scope: TicketScope): MaintenanceTicket[] {
  return visiblePartitions(scope).flatMap(p => [...p.values()]).sort(byCreatedDesc)
}

/** Number of cached tickets across all organisations (readiness only; reveals no ticket). */
export function cachedTicketCount(): number {
  return ticketPartitionIndex.size
}

/** Empties the cache (tests). */
export function resetTicketsStore(): void {
  ticketPartitions.clear()
  ticketPartitionIndex.clear()
}

/**
 * Adds a BFF-created ticket. The organisation is required: `null` for a global ticket,
 * {@link UNASSIGNED_ORGANIZATION} when it is unknown.
 */
export function addTicketToStore(ticket: MaintenanceTicket & { organizationId: string | null }): MaintenanceTicket {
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
  placeTicket(ticket)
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
  const organizationId = pick(t, 'organizationId', 'OrganizationId')
  return {
    id,
    // Only when the backend sent it: a missing field must not turn the ticket global.
    ...(organizationId !== undefined ? { organizationId: organizationId === null ? null : String(organizationId) } : {}),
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
 * Caches a backend ticket (the backend's copy wins). Backend list / update responses carry no
 * comments, attachments or history; an empty list there keeps the cached one instead of wiping it.
 * A ticket without an `organizationId` keeps the cached one, or `fallbackOrganizationId` when new
 * (the caller's organisation; {@link UNASSIGNED_ORGANIZATION} when unknown, so it fails closed).
 */
export function upsertTicketInStore(ticket: MaintenanceTicket, fallbackOrganizationId: string | null = UNASSIGNED_ORGANIZATION): MaintenanceTicket {
  const existing = findCachedTicket(SYSTEM_TICKET_SCOPE, ticket.id)
  const keep = <T>(incoming: T[] | undefined, cached: T[] | undefined): T[] =>
    incoming && incoming.length > 0 ? incoming : (cached ?? incoming ?? [])
  const merged: MaintenanceTicket = existing
    ? {
        ...existing,
        ...ticket,
        organizationId: ticket.organizationId !== undefined ? ticket.organizationId : existing.organizationId,
        comments: keep(ticket.comments, existing.comments),
        attachments: keep(ticket.attachments, existing.attachments),
        changeHistory: keep(ticket.changeHistory, existing.changeHistory)
      }
    : { ...ticket, organizationId: ticket.organizationId !== undefined ? ticket.organizationId : fallbackOrganizationId }
  placeTicket(merged)
  return merged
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

/** A cached ticket by id or ticket number, only within the scope's partitions. */
export function findCachedTicket(scope: TicketScope, idOrNumber: string): MaintenanceTicket | undefined {
  for (const partition of visiblePartitions(scope)) {
    const byId = partition.get(idOrNumber)
    if (byId) return byId
  }
  for (const partition of visiblePartitions(scope)) {
    for (const ticket of partition.values()) {
      if (ticket.ticketNumber === idOrNumber) return ticket
    }
  }
  return undefined
}

/** Fields an edit (PATCH body) may never set: identity, tenancy and the BFF-kept collections. */
const PROTECTED_TICKET_FIELDS = ['id', 'organizationId', 'comments', 'attachments', 'changeHistory'] as const

/** The edit without {@link PROTECTED_TICKET_FIELDS}. */
export function editableTicketFields(updates: Partial<MaintenanceTicket>): Partial<MaintenanceTicket> {
  const editable: Partial<MaintenanceTicket> = { ...updates }
  for (const field of PROTECTED_TICKET_FIELDS) delete editable[field]
  return editable
}

export function updateTicketInStore(
  scope: TicketScope,
  id: string,
  updates: Partial<MaintenanceTicket>
): MaintenanceTicket | undefined {
  const ticket = findCachedTicket(scope, id)
  if (!ticket) return undefined

  const oldStatus = ticket.status
  Object.assign(ticket, editableTicketFields(updates), { updatedAt: new Date().toISOString() })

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
  scope: TicketScope,
  id: string,
  newStatus: TicketStatus,
  actor: string = 'System'
): MaintenanceTicket | undefined {
  const ticket = findCachedTicket(scope, id)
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
  scope: TicketScope,
  ticketId: string,
  input: Omit<TicketComment, 'id' | 'ticketId' | 'createdAt'> & Partial<Pick<TicketComment, 'id' | 'ticketId' | 'createdAt'>>
): TicketComment | undefined {
  const ticket = findCachedTicket(scope, ticketId)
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
  scope: TicketScope,
  ticketId: string,
  attachment: Omit<TicketAttachment, 'id' | 'ticketId' | 'uploadedAt'> & { id?: string },
  commentId?: string
): TicketAttachment | undefined {
  const ticket = findCachedTicket(scope, ticketId)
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
  scope: TicketScope,
  ticketId: string,
  technicianName: string
): MaintenanceTicket | undefined {
  const ticket = findCachedTicket(scope, ticketId)
  if (!ticket) return undefined

  ticket.reservedBy = technicianName
  ticket.assignedTechnicianName = technicianName
  ticket.updatedAt = new Date().toISOString()
  return ticket
}

export function qrPickupTicketInStore(
  scope: TicketScope,
  ticketId: string,
  technicianName?: string
): MaintenanceTicket | undefined {
  const ticket = findCachedTicket(scope, ticketId)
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
  scope: TicketScope,
  ticketId: string,
  updates: Partial<MaintenanceTicket>,
  editorName: string,
  reason?: string
): MaintenanceTicket | undefined {
  const ticket = findCachedTicket(scope, ticketId)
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

  Object.assign(ticket, editableTicketFields(updates), { updatedAt: now })
  return ticket
}

export function autoCloseTicketInStore(
  scope: TicketScope,
  ticketId: string,
  details?: { machineId?: string; controllerId?: string; clearedReason?: string; resolutionNotes?: string }
): MaintenanceTicket | undefined {
  const ticket = findCachedTicket(scope, ticketId)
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

  addCommentToTicket(scope, ticket.id, {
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
  scope: TicketScope,
  ticketId: string,
  retractedBy: string,
  reason?: string
): MaintenanceTicket | undefined {
  const ticket = findCachedTicket(scope, ticketId)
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

  addCommentToTicket(scope, ticket.id, {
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

/**
 * Line-stop minutes of the last week, per department and the five worst machines, over the given
 * tickets (the caller's own: the backend's `stoppage-stats` is used when reachable).
 */
export function computeStoppageStats(allTickets: MaintenanceTicket[]) {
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
