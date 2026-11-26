import type { AgentLifecycleInfo } from './domain'

/**
 * Canonical ticket status — exactly 5 values, matching the backend enum.
 */
export type TicketStatus = 'Open' | 'InProgress' | 'Pending' | 'Resolved' | 'Closed'

export type TicketPriority = 'Low' | 'Medium' | 'High' | 'Critical'

/**
 * Describes why a ticket is in the Pending state.
 * Maps to the backend PendingReason enum.
 */
export type PendingReason = 'None' | 'Parts' | 'ExternalOk' | 'Action' | 'SignOff' | 'External' | 'Custom'

export type EscalationHandoverState = 'None' | 'Notification' | 'HandOff' | 'ParallelWork' | 'HandedOffToField'

/** Who raised a ticket. `TerminalKiosk`: a kiosk ticket (POST /api/v1/terminal/tickets), stored as that string. */
export type TicketOriginatorType = 'MachineAutomatic' | 'ScheduledMaintenance' | 'ManualUser' | 'TerminalKiosk'

export type TicketIssueType = 'Transient' | 'Maintenance' | 'Improvement' | 'Other'

export type ResponsibleDepartment =
  | 'Assy'
  | 'SMT'
  | 'Test'
  | 'IT'
  | 'MES'
  | 'SAP'
  | 'ProcessEngineering'
  | 'ProductOwner'
  | 'Mechanical'
  | 'Robotics'
  | 'Vision'
  | string

export interface TicketChangeRecord {
  id: string
  timestamp: string
  changedBy: string
  field: string
  oldValue?: unknown
  newValue?: unknown
  note?: string
}

export interface StoppageDepartmentSummary {
  department: string
  stoppageMinutes: number
  incidentCount: number
}

export interface StoppageStats {
  totalStoppageMinutesThisWeek: number
  totalLineStopIncidents: number
  departmentBreakdown: StoppageDepartmentSummary[]
  topWorstMachines: Array<{ machineName: string; totalStoppageMinutes: number; incidentCount: number }>
}

export interface StateTransitionMeta {
  fromStatus: TicketStatus
  toStatus: TicketStatus
  reason?: string
  actor?: string
}

export interface TicketComment {
  id: string
  ticketId: string
  authorUserId?: string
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
  url: string
}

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

export interface CameraInspectionData {
  capturedAt: string
  imageUrl: string
  defectType?: string
  confidence?: number
}

export interface ErrorTemplate {
  id: string
  category: 'Prevention' | 'Error' | 'Improvement' | 'ETC'
  errorGroup: string
  /** Symbolic error name (PLC enum name). */
  errorCode: string
  /** Numeric error code the PLC reports (optional). */
  numericCode?: number | null
  /** Latest immutable version of the definition (bumped by the backend whenever its content changes). */
  currentVersion?: number
  contentHash?: string | null
  shortDescription: string
  detailedDescription: string
  targetKanbanState: TicketStatus
  defaultTags: string[]
  sampleFbState?: FunctionBlockState
  sampleTelemetryKeys?: string[]
  affectedMachineTypes?: string[]
  /** Scope: technologies (e.g. Robotics), machine groups and machines the template applies to. */
  assignedTechnologies?: string[]
  assignedMachineGroups?: string[]
  assignedMachineIds?: string[]
}

/** One immutable version of an error definition (backend `TicketErrorTemplateVersionDto`). */
export interface ErrorTemplateVersion {
  definitionId: string
  version: number
  catalogRevision: number
  errorCode: string
  numericCode?: number | null
  category: string
  errorGroup: string
  shortDescription: string
  detailedDescription?: string | null
  /** Created, Renumbered, Renamed, Content, Retired, Migrated (comma-separated). */
  changeKind: string
  isRetired: boolean
  contentHash: string
  validFrom: string
  createdBy?: string | null
}

/** An error catalog's revision history (backend `ErrorCatalogDto`). */
export interface ErrorCatalogInfo {
  organizationId?: string | null
  revision: number
  definitions: number
  revisions: { revision: number; changedDefinitions: number; source: string; createdBy?: string | null; createdAt: string }[]
}

/** How the backend resolved a ticket's reported error code. */
export type ErrorResolutionKind = 'CatalogRevision' | 'Current' | 'History' | 'Unresolved'

/** The error definition version a ticket's code resolved to (snapshot carried by the single-ticket read). */
export interface TicketErrorDefinition {
  definitionId: string
  version: number
  catalogRevision?: number | null
  errorCode: string
  numericCode?: number | null
  shortDescription: string
  category?: string | null
  errorGroup?: string | null
  isRetired?: boolean
}

export type MachineGroupType =
  | 'BusinessUnit'
  | 'Project'
  | 'Line'
  | 'SubLine'
  | 'Machine'
  | 'Technological'
  | 'Customer'
  | 'Manual'

export interface MachineGroup {
  id: string
  name: string
  description?: string
  parentId?: string | null
  machineIds: string[]
  machineTypes?: string[]
  color?: string
  icon?: string
  leadEngineerId?: string
  leadEngineerName?: string
  groupType?: MachineGroupType
  interfaceContract?: string
  technologyKey?: string
  /** Owning organisation (tenant); null for platform-managed groups. */
  organizationId?: string | null
}

/**
 * Wire values of Heimdall.Contracts.Enums.DelegationDiscipline. The backend has no global
 * JsonStringEnumConverter, so enums are serialized as integers.
 */
export const DelegationDisciplineValue = {
  Mechanical: 1,
  Controls: 2,
  Electrical: 3,
  Safety: 4,
  Quality: 5,
  Process: 6,
  Tooling: 7,
  General: 99
} as const

/** Wire values of the Heimdall.Contracts.Enums.WorkerScheduleType [Flags] enum (bitwise OR of these). */
export const WorkerScheduleFlag = {
  Shift: 1,
  OfficeTime: 2,
  OnCall: 4
} as const

export interface DedicatedPerson {
  userId: string
  userName: string
  email?: string
  source: string
  technology?: string
  isGroupMemberOverride?: boolean
  overriddenGroupName?: string
}

export interface DedicatedGroup {
  groupId: string
  groupName: string
  discipline: string
  technology?: string
  memberCount: number
  memberNames: string[]
}

export interface MachineDirectDedication {
  id: string
  targetType: 'person' | 'group'
  targetId: string
  targetName: string
  targetEmail?: string
  technology: string
  isTechnologySpecific: boolean
  isGroupMemberOverride: boolean
  overriddenGroupName?: string
  assignedAt: string
}

export interface InheritedDedication {
  machineGroupId: string
  machineGroupName: string
  groupType: string
  dedicatedPerson?: DedicatedPerson
  dedicatedGroup?: DedicatedGroup
}

export interface TechnologicalGroupDedication {
  groupId: string
  groupName: string
  technology: string
  isAutomaticallyDedicated: boolean
  isSuperseded: boolean
  supersededByUserId?: string
  supersededByUserName?: string
  memberUserIds: string[]
  memberNames: string[]
}

export interface MachineDedications {
  machineId: string
  machineName: string
  customIdentifier: string
  technologies: string[]
  directDedications?: MachineDirectDedication[]
  dedicatedPerson?: DedicatedPerson | null
  dedicatedGroup?: DedicatedGroup | null
  inheritedDedications: InheritedDedication[]
  technologicalGroupDedications: TechnologicalGroupDedication[]
}

export interface DedicatedMachineItem {
  machineId: string
  machineName: string
  customIdentifier: string
  machineType?: string
  groupName?: string
  technology?: string
  supersedesTechnologicalGroup?: boolean
  supersededGroupName?: string
}

export interface DedicatedMachineGroupItem {
  groupId: string
  groupName: string
  groupType: string
  machineCount: number
}

export interface UserTechnologicalCoverage {
  groupId: string
  groupName: string
  technology: string
  coveredMachines: DedicatedMachineItem[]
}

export interface UserDedications {
  userId: string
  userName: string
  directlyDedicatedMachines: DedicatedMachineItem[]
  dedicatedMachineGroups: DedicatedMachineGroupItem[]
  technologicalCoverage: UserTechnologicalCoverage[]
}

export interface TechnicianRule {
  id: string
  name: string
  technicianId: string
  technicianName: string
  technicianEmail?: string
  scopeType: 'technology' | 'group' | 'machine'
  targetId: string
  categoryFilter?: string
  backupTechnicianId?: string
  backupTechnicianName?: string
  assignedByRole?: 'shift_leader' | 'group_leader' | 'manager'
}

export interface ShiftAbsenceRecord {
  id: string
  technicianId: string
  technicianName: string
  reason: 'Sick' | 'Emergency' | 'Vacation' | 'Training' | 'Unplanned'
  startDate: string
  endDate: string
  markedBy: string
  backupTechnicianId?: string
  backupTechnicianName?: string
  active: boolean
}

/** One telemetry capture attached to a machine-raised ticket (backend `TicketTelemetryProbe`). */
export interface TicketTelemetryProbe {
  probeId: string
  datapointKey: string
  metricName: string
  numericValue?: number | null
  stringValue?: string | null
  unit?: string | null
  nominalLow?: number | null
  nominalHigh?: number | null
  /** ThresholdExceeded, AlarmBitSet, RateOfChangeSpike or Nominal. */
  triggerStatus: string
  sampledAt: string
  probeBuffer?: Array<{ timestamp: string; value: number }> | null
}

/** Provenance of a closing note: typed by a person (or recorded as a script gave it), or converted from free text. */
export type ClosingNoteSource = 'Manual' | 'Converted'

/**
 * A ticket's closing note (the backend's flat `closingNote*` fields, `utils/closingNote.ts`): Issue and Immediate
 * action (required when a person resolves), Root cause and Long-term action (may follow later), the technician's own
 * free text kept as written, and the provenance. A legacy note (an old resolution summary, a Lua or machine close)
 * holds free text only. The one type every note reader and writer uses.
 */
export interface TicketClosingNote {
  issue: string | null
  immediateAction: string | null
  rootCause: string | null
  longTermAction: string | null
  freeText: string | null
  source: ClosingNoteSource
  /** Converter that proposed the note (converted notes only). */
  converterId: string | null
  /** Whether a person reviewed a converted note before it was saved; null for manual notes. */
  reviewed: boolean | null
  recordedBy: string | null
  recordedAt: string | null
}

/** What the closing-note form edits (`components/tickets/ClosingNoteForm.vue`); empty strings for empty parts. */
export interface ClosingNoteDraft {
  issue: string
  immediateAction: string
  rootCause: string
  longTermAction: string
  freeText: string
}

export interface MaintenanceTicket {
  id: string
  ticketNumber: string
  /** Owning organisation; null = a shared ticket (read-only for organisation users, `rowChangeRefusal`). */
  organizationId?: string | null
  stationId?: string
  stationName?: string
  machineType?: string
  groupId?: string
  controllerId?: string
  controllerName?: string
  title: string
  description?: string
  status: TicketStatus
  priority: TicketPriority
  category?: 'Prevention' | 'Error' | 'Improvement' | 'ETC' | string
  issueType?: TicketIssueType
  originatorType?: TicketOriginatorType
  isLineStop?: boolean
  lineStopDurationMinutes?: number
  responsibleDepartment?: ResponsibleDepartment
  externalOperatorId?: string
  externalOperatorName?: string
  startedAt?: string
  qrScannedAt?: string
  reactionTimeMinutes?: number
  reservedBy?: string
  /** Created while offline and still queued for sync (OfflineQueueMaintenanceProvider). */
  isOfflinePending?: boolean
  errorGroup?: string
  errorCode?: string
  tags?: string[]
  fbState?: FunctionBlockState
  sfc?: string
  cameraInspection?: CameraInspectionData
  telemetrySnapshot?: TelemetrySnapshot | Record<string, any>
  // Machine-raised context (PLC / controller alarm)
  alarmCode?: string | null
  plcErrorId?: string | null
  /** What the client reported besides the alarm code (kept as sent). */
  reportedErrorNumber?: number | null
  reportedErrorName?: string | null
  reportedCatalogRevision?: number | null
  /** Server-side resolution of the reported code to a versioned error definition. */
  errorResolution?: ErrorResolutionKind | null
  errorDefinitionId?: string | null
  errorDefinitionVersion?: number | null
  errorCatalogRevision?: number | null
  errorDefinition?: TicketErrorDefinition | null
  /** Controller address or hostname that raised the alarm (e.g. AMS NetId, OPC UA endpoint). */
  controllerSource?: string | null
  targetComponentId?: string | null
  targetComponentBmk?: string | null
  telemetryProbes?: TicketTelemetryProbe[]
  // Pending details
  pendingReason?: PendingReason | null
  pendingDetails?: string | null
  // Escalation (orthogonal to status)
  isEscalated?: boolean
  escalationReason?: string | null
  escalationTarget?: 'DedicatedEngineer' | 'Management' | string | null
  escalationHandoverState?: EscalationHandoverState | null
  /** Highest escalation-matrix level reached (0 = never escalated); server-owned. */
  escalationLevel?: number
  escalationLevelReachedAt?: string | null
  escalatedAt?: string | null
  escalatedBy?: string | null
  escalationClosedAt?: string | null
  escalationClosedBy?: string | null
  /** Level a person acknowledged ("I have seen this"), by whom and when; server-owned, cleared when a level is reached. */
  escalationAcknowledgedLevel?: number | null
  escalationAcknowledgedBy?: string | null
  escalationAcknowledgedAt?: string | null
  /** Escalated and the current level acknowledged (the backend's `escalationAcknowledged`). */
  escalationAcknowledged?: boolean
  /** Closing note (null: none recorded; absent: not loaded). */
  closingNote?: TicketClosingNote | null
  // Assignment & tracking
  reportedByUserId?: string
  reportedByUserName?: string
  assignedTechnicianId?: string
  assignedTechnicianName?: string
  createdAt: string
  updatedAt: string
  slaDueAt?: string
  resolvedAt?: string
  comments: TicketComment[]
  attachments: TicketAttachment[]
  changeHistory?: TicketChangeRecord[]
  metadata?: Record<string, any>
  /**
   * Open blocking linked tasks (the closure gate's count; server-owned, from the backend's ticket list and read
   * endpoints). Absent when unknown: the kanban and list then rely on the 409.
   */
  blockingTaskCount?: number
}

export interface CreateTicketInput {
  title: string
  description?: string
  stationId?: string
  stationName?: string
  machineType?: string
  groupId?: string
  controllerId?: string
  controllerName?: string
  priority: TicketPriority
  category?: 'Prevention' | 'Error' | 'Improvement' | 'ETC' | string
  issueType?: TicketIssueType
  originatorType?: TicketOriginatorType
  isLineStop?: boolean
  responsibleDepartment?: ResponsibleDepartment
  externalOperatorId?: string
  externalOperatorName?: string
  errorGroup?: string
  errorCode?: string
  tags?: string[]
  reportedByUserName?: string
  assignedTechnicianName?: string
  /** Machine state captured when the ticket was raised (alert rules, PLC alarms). */
  telemetrySnapshot?: TelemetrySnapshot | Record<string, any>
  metadata?: Record<string, any>
}

export interface TicketFilter {
  status?: TicketStatus | 'all'
  priority?: TicketPriority | 'all'
  query?: string
  stationId?: string
  machineType?: string
  groupId?: string
  tag?: string
  category?: string
  controllerId?: string
  assignedTo?: string
  sortBy?: string
  sortOrder?: 'asc' | 'desc'
  page?: number
  pageSize?: number
}

export interface TicketMetrics {
  totalTickets: number
  filteredCount?: number
  openCount: number
  inProgressCount: number
  pendingCount: number
  resolvedCount: number
  closedCount: number
  escalatedCount: number
  criticalCount: number
  overdueCount: number
  /** Backend `slaCompliancePercentage` (fleet summary); null when unknown. */
  slaCompliancePercent: number | null
}

export interface MaintenanceEvent {
  type:
    | 'TicketCreated'
    | 'TicketUpdated'
    | 'TicketDeleted'
    | 'StatusChanged'
    | 'NewComment'
    | 'CriticalAlert'
    | 'ReceiveNotification'
    | 'InventoryUpdated'
    | 'TelemetryReceived'
    | 'StationTelemetryReceived'
    | 'StationOscillationReceived'
    | 'AgentLifecycleChanged'
    | 'AlertRaised'
    | 'LuaScriptRunFinished'
    | 'LuaAccessRequestChanged'
    | 'TaskBoardChanged'
  ticketId?: string
  ticket?: MaintenanceTicket
  status?: TicketStatus
  comment?: TicketComment
  stationName?: string
  message?: string
  hostname?: string
  mac?: string
  source?: string
  /** InventoryUpdated: the changed inventory items; null / absent when the event names none. */
  itemIds?: string[] | null
  summary?: any
  /** AgentLifecycleChanged: the client PC and its lifecycle report. */
  lifecycle?: AgentLifecycleEvent
  /** AlertRaised: backend `AlertRaisedBroadcastDto` (alertId, ruleId, ruleName, stationId, severity, message, observedValue, threshold, triggeredAt). */
  alert?: Record<string, unknown>
  /** LuaScriptRunFinished: backend `LuaScriptRunDto` (a scheduled / run-now Lua script run finished). */
  luaRun?: import('./lua').LuaScriptRun
  /** LuaAccessRequestChanged: backend `LuaAccessRequestDto` (a request was filed, decided, revoked or invalidated). */
  luaAccessRequest?: import('./lua').LuaAccessRequest
  /** TaskBoardChanged: backend `TaskBoardChangeDto` (which task changed and how; ids only). */
  taskBoardChange?: TaskBoardChangeEvent
  timestamp: string
}

/** Payload of the hub's `TaskBoardChanged` (backend `TaskBoardChangeDto`, API reference section 1.16). */
export interface TaskBoardChangeEvent {
  taskId: string
  taskKey: string | null
  change: 'created' | 'updated' | 'deleted' | 'blockers' | 'comments'
  /** The other task of a dependency change; the former blockers / blocked tasks of a deleted task. */
  relatedTaskIds: string[]
}

/** Payload of the hub's `AgentLifecycleChanged` (backend `AgentLifecycleBroadcastDto`), normalized. */
export interface AgentLifecycleEvent extends AgentLifecycleInfo {
  clientPcId: string
  machineIdentifier?: string
  hostname?: string | null
}

export interface IMaintenanceService {
  getTickets(filter?: TicketFilter): Promise<MaintenanceTicket[]>
  getTicketById(id: string): Promise<MaintenanceTicket | null>
  createTicket(ticket: CreateTicketInput): Promise<MaintenanceTicket>
  updateTicket(id: string, updates: Partial<MaintenanceTicket>): Promise<MaintenanceTicket>
  updateTicketStatus(id: string, status: TicketStatus, technicianName?: string, extra?: Record<string, any>): Promise<MaintenanceTicket>
  setPending(id: string, reason: PendingReason, details?: string): Promise<MaintenanceTicket>
  escalate(id: string, reason: string, escalatedBy: string, handoverState?: EscalationHandoverState, target?: string): Promise<MaintenanceTicket>
  resolveEscalation(id: string, resolvedBy: string): Promise<MaintenanceTicket>
  reserveTicket(ticketId: string, technicianName: string): Promise<MaintenanceTicket>
  qrPickup(ticketId: string, technicianName?: string): Promise<MaintenanceTicket>
  editWithHistory(ticketId: string, updates: Partial<MaintenanceTicket>, editorName: string, reason?: string): Promise<MaintenanceTicket>
  getStoppageStats?(): Promise<StoppageStats>
  addComment(ticketId: string, authorName: string, content: string): Promise<TicketComment>
  uploadAttachment?(ticketId: string, file: File): Promise<TicketAttachment>
  getMetrics(): Promise<TicketMetrics>
  /** Offline-capable providers: number of queued mutations not yet synced to the backend. */
  getPendingSyncCount?(): Promise<number>
  subscribeToEvents(listener: (event: MaintenanceEvent) => void): () => void
  /** Live providers: narrow station telemetry to these stations until the returned function is called. */
  subscribeStations?(stationIds: Iterable<string | null | undefined>): () => void
  /** Live providers: keep organisation-wide station telemetry (fleet views) until released. */
  holdFleetTelemetry?(): () => void
}
