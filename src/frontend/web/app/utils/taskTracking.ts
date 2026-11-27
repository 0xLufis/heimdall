import { apiV1 } from '~/utils/apiV1'
import { asFetchError, fetchErrorMessage, fetchErrorStatus } from './fetchError'
import { isGlobalRowReadOnly } from './tenantRows'
import { POLICY_ROLES, ROLE_LABELS, roleSatisfies } from './roles'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

/**
 * Task tracking: tasks linked to maintenance (SLA) tickets on the built-in task board, in Jira or in
 * a generic tracker, and the closure gate (a ticket closes only when every blocking task is done).
 * Types mirror the backend DTOs (`TaskTrackingDtos.cs`); the calls go through the BFF routes in
 * `server/api/tickets/[id]/task-links`, `server/api/tasks` and `server/api/integrations/task-trackers`.
 */

export type TaskProvider = 'heimdall' | 'jira' | 'generic'
export type TaskStatusCategory = 'ToDo' | 'InProgress' | 'Done' | 'Unknown'
export type TaskBoardStatus = 'ToDo' | 'InProgress' | 'Done'
/** Urgency, same vocabulary as ticket priority (`TaskBoardPriorities`). */
export type TaskPriority = 'Low' | 'Medium' | 'High' | 'Critical'
/** Impact (`TaskBoardSeverities`): Minor, Moderate, Major (station / quality affected), Critical (production stopped or safety). */
export type TaskSeverity = 'Minor' | 'Moderate' | 'Major' | 'Critical'

export interface TicketTaskLink {
  id: string
  ticketId: string
  provider: TaskProvider
  connectionId: string | null
  connectionName: string | null
  externalKey: string
  externalId: string | null
  url: string | null
  title: string | null
  status: string | null
  statusCategory: TaskStatusCategory
  assignee: string | null
  blocksClosure: boolean
  lastSyncedAt: string | null
  lastSyncError: string | null
  createdBy: string | null
  createdAt: string
}

export interface TicketTaskLinks {
  ticketId: string
  ticketStatus: string
  canClose: boolean
  closureBlockedReason: string | null
  links: TicketTaskLink[]
}

export interface LinkedTicketRef {
  ticketId: string
  ticketNumber: string | null
  title: string
  status: string
  blocksClosure: boolean
}

export interface TaskBoardTask {
  id: string
  taskKey: string | null
  title: string
  description: string | null
  status: TaskBoardStatus
  priority: TaskPriority
  severity: TaskSeverity
  assignee: string | null
  dueAt: string | null
  sortOrder: number
  organizationId: string | null
  createdBy: string | null
  createdAt: string
  updatedAt: string
  completedAt: string | null
  linkedTickets: LinkedTicketRef[]
  /** The assignee as a person (`auth.user.id` of a member of the task's organisation); null for free text. */
  assigneeUserId: string | null
  /** Tasks that must be Done first (Done ones included), ordered by key. */
  blockedBy: TaskRef[]
  /** Tasks waiting for this one, ordered by key. */
  blocks: TaskRef[]
  /** A blocker is not Done: a move to Done answers 409 `TaskBlocked`. */
  isBlocked: boolean
  /** Resolved mentions of the description. */
  mentions: TaskMention[]
  /** Mention tokens of the description that stay plain text. */
  unresolvedMentions: UnresolvedMention[]
  commentCount: number
}

/** Another board task as a task refers to it (blocker, blocked task, open blocker of a refused move). */
export interface TaskRef {
  id: string
  key: string | null
  title: string
  status: TaskBoardStatus
  assignee: string | null
}

/** Kinds of objects a description or comment can mention (`TaskMentionKinds`). */
export type MentionKind = 'user' | 'ticket' | 'machine' | 'part' | 'task' | 'client' | 'machine-group' | 'personnel-group'

/** A resolved mention: label = the target's name at save time; url only for kind task. */
export interface TaskMention {
  kind: MentionKind
  id: string
  label: string
  url: string | null
}

/** A token that stays plain text (unknown kind, unknown / invisible target): kind canonical when known. */
export interface UnresolvedMention {
  kind: string
  id: string
  label: string
  token: string
}

export interface TaskComment {
  id: string
  taskId: string
  authorUserId: string | null
  authorName: string | null
  body: string
  createdAt: string
  editedAt: string | null
  mentions: TaskMention[]
  unresolvedMentions: UnresolvedMention[]
  /** The caller may edit / delete it (author or comment moderator). */
  canEdit: boolean
}

/** A mention picker candidate; `token` is ready to insert. */
export interface MentionCandidate {
  kind: MentionKind
  id: string
  label: string
  detail: string | null
  url: string | null
  score: number
  token: string
}

export type TaskOverviewScope = 'mine' | 'team' | 'organization'
export type TaskOverviewGroupBy = 'assignee' | 'personnelGroup' | 'status'

export interface TaskOverviewCounts {
  total: number
  toDo: number
  inProgress: number
  done: number
  /** Not Done. */
  open: number
  /** Open, due date in the past. */
  overdue: number
  /** Open, due within `dueSoonDays` (not overdue). */
  dueSoon: number
  /** Open with a blocker that is not Done. */
  blocked: number
  /** Open without an assignee. */
  unassigned: number
}

export interface TaskOverviewTask {
  id: string
  key: string | null
  title: string
  status: string
  priority: string
  severity: string
  assignee: string | null
  assigneeUserId: string | null
  dueAt: string | null
  isOverdue: boolean
  isDueSoon: boolean
  isBlocked: boolean
}

export interface TaskOverviewGroup {
  /** User id, `name:<text>` for a free-text assignee, a personnel group id, a status; null for the catch-all buckets. */
  key: string | null
  label: string
  counts: TaskOverviewCounts
  openTasks: TaskOverviewTask[]
  openTasksTruncated: boolean
}

export interface TaskBoardOverview {
  scope: TaskOverviewScope
  groupBy: TaskOverviewGroupBy
  generatedAt: string
  dueSoonDays: number
  /** mine / team: whose tasks are counted; [] for organization. */
  people: Array<{ userId: string; name: string }>
  totals: TaskOverviewCounts
  groups: TaskOverviewGroup[]
  /** More than the 10000 tasks the overview reads existed. */
  truncated: boolean
}

/** Body of a refused move / edit to Done (409 `TaskBlocked`). */
export interface TaskBlockedError {
  code: number
  codeName: 'TaskBlocked'
  message: string
  taskId: string
  taskKey: string | null
  openBlockers: TaskRef[]
}

export interface TaskTrackerConnection {
  id: string
  organizationId: string | null
  name: string
  provider: Exclude<TaskProvider, 'heimdall'>
  enabled: boolean
  baseUrl: string | null
  deployment: 'cloud' | 'datacenter' | null
  username: string | null
  hasApiToken: boolean
  hasWebhookSecret: boolean
  defaultProjectKey: string | null
  defaultIssueType: string | null
  settingsJson: string | null
  autoCloseTickets: boolean
  pollIntervalSeconds: number
  webhooksEnabled: boolean
  webhookPath: string
  lastPolledAt: string | null
  nextPollAt: string | null
  consecutiveFailures: number
  lastError: string | null
  lastWebhookAt: string | null
  linkCount: number
  createdAt: string
  updatedAt: string
}

/** An open task named by a 409 of the closure gate. */
export interface OpenBlockingTask {
  linkId: string
  provider: TaskProvider
  key: string
  title: string | null
  status: string | null
  statusCategory: TaskStatusCategory
  url: string | null
}

export const TASK_BOARD_COLUMNS: ReadonlyArray<{ id: TaskBoardStatus; label: string }> = [
  { id: 'ToDo', label: 'To do' },
  { id: 'InProgress', label: 'In progress' },
  { id: 'Done', label: 'Done' }
]

/** Badge classes of a status category (Done green, in progress blue, to do slate, unknown amber). */
export function statusCategoryClass(category: TaskStatusCategory | string | null | undefined): string {
  switch (category) {
    case 'Done': return 'bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border-emerald-500/30'
    case 'InProgress': return 'bg-blue-500/10 text-blue-700 dark:text-blue-400 border-blue-500/30'
    case 'ToDo': return 'bg-slate-500/10 text-slate-700 dark:text-slate-300 border-slate-500/30'
    default: return 'bg-amber-500/10 text-amber-800 dark:text-amber-400 border-amber-500/30'
  }
}

/** Short label of a category, for chips when the tracker's own status name is missing. */
export function statusCategoryLabel(category: TaskStatusCategory | string | null | undefined): string {
  const known = category === 'Done' || category === 'InProgress' || category === 'ToDo'
  return translate(currentAppLocale(), `tickets.links.statusCategory.${known ? category : 'unknown'}`)
}

export function providerLabel(provider: TaskProvider | string): string {
  switch (provider) {
    case 'heimdall': return translate(currentAppLocale(), 'tickets.links.provider.heimdall')
    case 'jira': return 'Jira'
    default: return translate(currentAppLocale(), 'tickets.links.provider.tracker')
  }
}

/** Blocking links that are not done (unknown counts as open, like the backend gate). */
export function openBlockingLinks(links: ReadonlyArray<Pick<TicketTaskLink, 'blocksClosure' | 'statusCategory'>>) {
  return links.filter(l => l.blocksClosure && l.statusCategory !== 'Done')
}

/**
 * Why the viewer may not lift the closure gate of `link` (stop it blocking, or unlink it), or null when they may.
 * Mirrors the backend (review r9 A-6, `TicketTaskLinkController.MayLiftClosureGateAsync`): a blocking link whose task
 * is not done (unknown counts as open) is unblocked or unlinked only by holders of `DelegationManagement` (leads and
 * managers); anyone else finishes the task first. A link that does not block, or whose task is done, is free.
 */
export function closureGateLiftRefusal(link: Pick<TicketTaskLink, 'blocksClosure' | 'statusCategory'>, role: unknown): string | null {
  if (openBlockingLinks([link]).length === 0 || roleSatisfies(role, 'DelegationManagement')) return null
  const roles = POLICY_ROLES.DelegationManagement.map(r => ROLE_LABELS[r]).join(', ')
  return translate(currentAppLocale(), 'tickets.links.liftRefusal', { roles })
}

/**
 * Whether a ticket may move to Closed, from its links; mirrors `TicketClosureGate` so the UI can
 * disable Close before the backend's 409. `reason` names the open tasks.
 */
export function closureGate(links: ReadonlyArray<TicketTaskLink>): { canClose: boolean; reason: string | null } {
  const open = openBlockingLinks(links) as TicketTaskLink[]
  if (open.length === 0) return { canClose: true, reason: null }
  const keys = open.map(l => `${l.externalKey} (${l.status || statusCategoryLabel(l.statusCategory)})`).join(', ')
  return {
    canClose: false,
    reason: open.length === 1
      ? translate(currentAppLocale(), 'tickets.links.gateOne', { keys })
      : translate(currentAppLocale(), 'tickets.links.gateMany', { count: open.length, keys })
  }
}

/**
 * The backend's `blockingTaskCount` of a ticket payload (open blocking linked tasks, as `TicketClosureGate` counts
 * them; the ticket list and read endpoints fill it). Undefined when the payload has none: not computed, so a cached
 * count is kept and nothing is pre-empted (the 409 still refuses).
 */
export function blockingTaskCountOf(raw: unknown): number | undefined {
  const r = raw as { blockingTaskCount?: unknown; BlockingTaskCount?: unknown } | null | undefined
  const value = r?.blockingTaskCount ?? r?.BlockingTaskCount
  return typeof value === 'number' && Number.isInteger(value) && value >= 0 ? value : undefined
}

/**
 * Why the ticket cannot be moved to Closed from the kanban or list view ("2 linked tasks still open"), or null when
 * its linked tasks do not hold it (none open, already closed, or the count is unknown).
 */
export function closeBlockedByLinkedTasks(ticket: { status?: string | null; blockingTaskCount?: number | null }): string | null {
  const open = ticket.blockingTaskCount ?? 0
  if (open <= 0 || ticket.status === 'Closed') return null
  return translate(currentAppLocale(), 'tickets.links.stillOpen', { count: open })
}

/** The open tasks of a closure-gate refusal (409 TicketClosureBlocked), or null for any other error. */
export function closureBlockedTasks(caught: unknown): OpenBlockingTask[] | null {
  if (fetchErrorStatus(caught) !== 409) return null
  const e = asFetchError(caught)
  const bodies = [e.data, (e.data as { data?: unknown } | undefined)?.data, e.response?._data]
  for (const body of bodies) {
    const b = body as { codeName?: string; openTasks?: OpenBlockingTask[] } | undefined
    if (b && (b.codeName === 'TicketClosureBlocked' || Array.isArray(b.openTasks))) return b.openTasks ?? []
  }
  return null
}

/** The body of a 409 `TaskBlocked` (a move / edit to Done while a blocker is open), or null for any other error. */
export function taskBlockedError(caught: unknown): TaskBlockedError | null {
  if (fetchErrorStatus(caught) !== 409) return null
  const e = asFetchError(caught)
  const bodies = [e.data, (e.data as { data?: unknown } | undefined)?.data, e.response?._data]
  for (const body of bodies) {
    const b = body as Partial<TaskBlockedError> | undefined
    if (b && (b.codeName === 'TaskBlocked' || Array.isArray(b.openBlockers))) {
      return { code: b.code ?? 2009, codeName: 'TaskBlocked', message: b.message ?? '', taskId: b.taskId ?? '', taskKey: b.taskKey ?? null, openBlockers: b.openBlockers ?? [] }
    }
  }
  return null
}

/** Blockers of a task that are not Done (the ones that hold it). */
export function openBlockers(task: Pick<TaskBoardTask, 'blockedBy'>): TaskRef[] {
  return (task.blockedBy ?? []).filter(b => b.status !== 'Done')
}

/** "TASK-000011 (In progress), TASK-000014 (To do)": open blockers named for a tooltip or a toast. */
export function blockerList(blockers: readonly TaskRef[]): string {
  return blockers.map(b => `${b.key ?? b.title} (${statusCategoryLabel(b.status)})`).join(', ')
}

/**
 * Shown instead of the edit, move, delete and dependency actions of a shared task the viewer may not change (the
 * English text; `taskReadOnlyReason` answers it in the current language, `tasks.rules.sharedReadOnly`).
 */
export const SHARED_TASK_READ_ONLY_REASON = 'Shared task (no organisation): read-only for organisation users, only platform administrators change it. You can still comment.'

/**
 * Why the viewer may not change `task`, or null when they may: a shared task (no organisation) is read-only for
 * everyone but platform administrators and the plant director (`plantWideAccess`, `hasPlantWideAccess`), as the
 * backend answers 403 `AccessDenied` to a tenant's edit, move, delete and blocker changes (review r8 C3). Comments and
 * ticket links are not affected.
 */
export function taskReadOnlyReason(task: Pick<TaskBoardTask, 'organizationId'> | null | undefined, plantWideAccess: boolean): string | null {
  return isGlobalRowReadOnly(task, plantWideAccess) ? translate(currentAppLocale(), 'tasks.rules.sharedReadOnly') : null
}

/**
 * Why `task` cannot move to Done (its open blockers), or null when nothing holds it. Mirrors the backend's move
 * rule so the board refuses before the request; the 409 stays the authority.
 */
export function doneRefusalReason(task: Pick<TaskBoardTask, 'taskKey' | 'title' | 'blockedBy' | 'isBlocked'>): string | null {
  const open = openBlockers(task)
  if (!task.isBlocked && open.length === 0) return null
  const name = task.taskKey ?? task.title
  if (open.length === 0) return translate(currentAppLocale(), 'tasks.rules.doneWhileBlocked', { name })
  return blockedDoneMessage(name, open)
}

/** "<task> cannot be done while its blocker(s) <list> is / are not done." in the current language. */
function blockedDoneMessage(name: string, open: readonly TaskRef[]): string {
  const key = open.length === 1 ? 'tasks.rules.doneBlockerOne' : 'tasks.rules.doneBlockerMany'
  return translate(currentAppLocale(), key, { name, blockers: blockerList(open) })
}

/** A user-facing message for a failed task move / edit: the open blockers of a 409 `TaskBlocked`, else the server's message. */
export function taskMoveErrorMessage(caught: unknown, fallback = translate(currentAppLocale(), 'tasks.toast.moveFailed')): string {
  const blocked = taskBlockedError(caught)
  if (blocked) {
    if (blocked.openBlockers.length === 0) return blocked.message || fetchErrorMessage(caught, fallback)
    return blockedDoneMessage(blocked.taskKey ?? translate(currentAppLocale(), 'tasks.words.theTask'), blocked.openBlockers)
  }
  return fetchErrorMessage(caught, fallback)
}

/** A user-facing message for a failed status change: the gate's reason when it refused closure. */
export function statusChangeErrorMessage(caught: unknown, fallback = 'Failed to update status.'): string {
  const blocked = closureBlockedTasks(caught)
  if (blocked) {
    const keys = blocked.map(t => t.key).join(', ')
    return keys ? `The ticket cannot be closed yet: linked task(s) ${keys} not done.` : fetchErrorMessage(caught, 'The ticket cannot be closed yet: linked tasks are not done.')
  }
  return fetchErrorMessage(caught, fallback)
}

// ---------------------------------------------------------------- API (BFF)

const linksBase = (ticketId: string) => `/api/v1/tickets/${encodeURIComponent(ticketId)}/task-links`

/** Whether the ticket id belongs to a backend ticket (only those have links). */
export function supportsTaskLinks(ticketId: string | null | undefined): boolean {
  return typeof ticketId === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(ticketId)
}

export const taskLinksApi = {
  list: (ticketId: string) => apiV1<TicketTaskLinks>(linksBase(ticketId)),
  add: (ticketId: string, body: { keyOrUrl: string; connectionId?: string | null; provider?: TaskProvider; blocksClosure?: boolean }) =>
    apiV1<TicketTaskLink>(linksBase(ticketId), { method: 'POST', body }),
  create: (ticketId: string, body: { title?: string; description?: string; assignee?: string; dueAt?: string | null; connectionId?: string | null; provider?: TaskProvider; projectKey?: string; issueType?: string; blocksClosure?: boolean; priority?: TaskPriority; severity?: TaskSeverity }) =>
    apiV1<TicketTaskLink>(`${linksBase(ticketId)}/create`, { method: 'POST', body }),
  setBlocking: (ticketId: string, linkId: string, blocksClosure: boolean) =>
    apiV1<TicketTaskLink>(`${linksBase(ticketId)}/${encodeURIComponent(linkId)}`, { method: 'PATCH', body: { blocksClosure } }),
  remove: (ticketId: string, linkId: string) =>
    apiV1(`${linksBase(ticketId)}/${encodeURIComponent(linkId)}`, { method: 'DELETE' }),
  refresh: (ticketId: string, linkId?: string) =>
    apiV1<TicketTaskLinks>(linkId ? `${linksBase(ticketId)}/${encodeURIComponent(linkId)}/refresh` : `${linksBase(ticketId)}/refresh`, { method: 'POST' })
}

export interface TaskBoardListQuery {
  status?: TaskBoardStatus
  assignee?: string
  q?: string
  priority?: TaskPriority
  severity?: TaskSeverity
  linked?: boolean
  ticketId?: string
  /** Exact user id of the assignee. */
  assigneeUserId?: string
  /** true: tasks with a blocker that is not Done; false: the others. */
  blocked?: boolean
  /** `kind:id`: tasks whose description or a comment mentions the target. */
  mentions?: string
  limit?: number
  /** manual (default), priority, severity, status, due, created, key, title. */
  sort?: string
  dir?: 'asc' | 'desc'
}

/**
 * Fields of a task write. Assignee: `assigneeUserId` names a person (wins), `assignee` free text; `''` in either
 * unassigns, leaving both out keeps the assignee.
 */
export interface TaskBoardTaskInput {
  title?: string
  description?: string
  assignee?: string
  assigneeUserId?: string
  dueAt?: string | null
  clearDueAt?: boolean
  status?: TaskBoardStatus
  priority?: TaskPriority
  severity?: TaskSeverity
}

const taskPath = (id: string) => `/api/v1/tasks/${encodeURIComponent(id)}`

export const taskBoardApi = {
  list: (query?: TaskBoardListQuery) => apiV1<TaskBoardTask[]>('/api/v1/tasks', { query }),
  get: (id: string) => apiV1<TaskBoardTask>(taskPath(id)),
  create: (body: TaskBoardTaskInput & { title: string }) =>
    apiV1<TaskBoardTask>('/api/v1/tasks', { method: 'POST', body }),
  update: (id: string, body: TaskBoardTaskInput) =>
    apiV1<TaskBoardTask>(taskPath(id), { method: 'PUT', body }),
  move: (id: string, status: TaskBoardStatus, sortOrder?: number) =>
    apiV1<TaskBoardTask>(`${taskPath(id)}/move`, { method: 'POST', body: { status, sortOrder } }),
  remove: (id: string) => apiV1(taskPath(id), { method: 'DELETE' }),
  /** `task` now waits for `blocker` (id or key); answers the blocked task. */
  addBlocker: (id: string, blocker: string) =>
    apiV1<TaskBoardTask>(`${taskPath(id)}/blockers`, { method: 'POST', body: { blocker } }),
  removeBlocker: (id: string, blockerId: string) =>
    apiV1<TaskBoardTask>(`${taskPath(id)}/blockers/${encodeURIComponent(blockerId)}`, { method: 'DELETE' }),
  comments: (id: string) => apiV1<TaskComment[]>(`${taskPath(id)}/comments`),
  addComment: (id: string, body: string) =>
    apiV1<TaskComment>(`${taskPath(id)}/comments`, { method: 'POST', body: { body } }),
  editComment: (id: string, commentId: string, body: string) =>
    apiV1<TaskComment>(`${taskPath(id)}/comments/${encodeURIComponent(commentId)}`, { method: 'PUT', body: { body } }),
  removeComment: (id: string, commentId: string) =>
    apiV1(`${taskPath(id)}/comments/${encodeURIComponent(commentId)}`, { method: 'DELETE' }),
  /** Mention picker candidates (`q` of at least two characters, else `[]`); `kinds` narrows, `limit` per kind. */
  mentionTargets: (q: string, kinds?: readonly MentionKind[], limit?: number) =>
    apiV1<MentionCandidate[]>('/api/v1/tasks/mention-targets', { query: { q, kinds: kinds?.length ? kinds.join(',') : undefined, limit } }),
  overview: (query: { scope?: TaskOverviewScope; groupBy?: TaskOverviewGroupBy; dueSoonDays?: number; openTasks?: number }) =>
    apiV1<TaskBoardOverview>('/api/v1/tasks/overview', { query })
}

export interface ConnectionInput {
  name?: string
  provider?: 'jira' | 'generic'
  enabled?: boolean
  baseUrl?: string
  deployment?: 'cloud' | 'datacenter'
  username?: string
  /** Undefined keeps the stored token, '' removes it. */
  apiToken?: string
  defaultProjectKey?: string
  defaultIssueType?: string
  settingsJson?: string
  autoCloseTickets?: boolean
  pollIntervalSeconds?: number
  webhooksEnabled?: boolean
}

export const trackerConnectionsApi = {
  list: () => apiV1<TaskTrackerConnection[]>('/api/v1/integrations/task-trackers'),
  create: (body: ConnectionInput) =>
    apiV1<{ connection: TaskTrackerConnection; webhookSecret: string }>('/api/v1/integrations/task-trackers', { method: 'POST', body }),
  update: (id: string, body: ConnectionInput) =>
    apiV1<TaskTrackerConnection>(`/api/v1/integrations/task-trackers/${encodeURIComponent(id)}`, { method: 'PUT', body }),
  remove: (id: string) => apiV1(`/api/v1/integrations/task-trackers/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  test: (id: string, key?: string) =>
    apiV1<{ success: boolean; message: string }>(`/api/v1/integrations/task-trackers/${encodeURIComponent(id)}/test`, { method: 'POST', query: key ? { key } : undefined }),
  rotateSecret: (id: string) =>
    apiV1<{ connectionId: string; webhookPath: string; secret: string }>(`/api/v1/integrations/task-trackers/${encodeURIComponent(id)}/webhook-secret`, { method: 'POST' })
}

/**
 * Settings presets of the generic provider for common trackers (`settingsJson`); `{baseUrl}` is the
 * connection's base URL, `{key}` the issue number / key.
 */
export const GENERIC_TRACKER_PRESETS: ReadonlyArray<{ id: string; label: string; baseUrlHint: string; settings: Record<string, unknown> }> = [
  {
    id: 'github',
    label: 'GitHub Issues',
    baseUrlHint: 'https://api.github.com/repos/<owner>/<repo>',
    settings: {
      statusUrlTemplate: '{baseUrl}/issues/{key}', statusPath: 'state', titlePath: 'title', assigneePath: 'assignee.login',
      doneValues: ['closed'], inProgressValues: [], authScheme: 'Bearer', webhookKeyPath: 'issue.number', webhookStatusPath: 'issue.state', webhookTitlePath: 'issue.title'
    }
  },
  {
    id: 'gitlab',
    label: 'GitLab Issues',
    baseUrlHint: 'https://gitlab.example.com/api/v4/projects/<id>',
    settings: {
      statusUrlTemplate: '{baseUrl}/issues/{key}', statusPath: 'state', titlePath: 'title', assigneePath: 'assignee.name',
      doneValues: ['closed'], inProgressValues: [], authHeader: 'PRIVATE-TOKEN', authScheme: '', webhookKeyPath: 'object_attributes.iid', webhookStatusPath: 'object_attributes.state'
    }
  },
  {
    id: 'azure-devops',
    label: 'Azure DevOps work items',
    baseUrlHint: 'https://dev.azure.com/<organization>/<project>',
    settings: {
      statusUrlTemplate: '{baseUrl}/_apis/wit/workitems/{key}?api-version=7.1', statusPath: 'fields.System.State', titlePath: 'fields.System.Title',
      assigneePath: 'fields.System.AssignedTo.displayName', doneValues: ['Done', 'Closed', 'Removed'], inProgressValues: ['Active', 'Committed', 'In Progress'],
      authScheme: 'Basic', webhookKeyPath: 'resource.workItemId', webhookStatusPath: 'resource.revision.fields.System.State'
    }
  }
]
