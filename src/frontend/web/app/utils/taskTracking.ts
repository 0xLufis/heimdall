import { asFetchError, fetchErrorMessage, fetchErrorStatus } from './fetchError'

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
  switch (category) {
    case 'Done': return 'Done'
    case 'InProgress': return 'In progress'
    case 'ToDo': return 'To do'
    default: return 'Unknown'
  }
}

export function providerLabel(provider: TaskProvider | string): string {
  switch (provider) {
    case 'heimdall': return 'Task board'
    case 'jira': return 'Jira'
    default: return 'Tracker'
  }
}

/** Blocking links that are not done (unknown counts as open, like the backend gate). */
export function openBlockingLinks(links: ReadonlyArray<Pick<TicketTaskLink, 'blocksClosure' | 'statusCategory'>>) {
  return links.filter(l => l.blocksClosure && l.statusCategory !== 'Done')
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
      ? `Waiting for linked task ${keys} to be done.`
      : `Waiting for ${open.length} linked tasks to be done: ${keys}.`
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
  return open === 1 ? '1 linked task still open' : `${open} linked tasks still open`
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

const linksBase = (ticketId: string) => `/api/tickets/${encodeURIComponent(ticketId)}/task-links`

/** Whether the ticket id belongs to a backend ticket (only those have links). */
export function supportsTaskLinks(ticketId: string | null | undefined): boolean {
  return typeof ticketId === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(ticketId)
}

export const taskLinksApi = {
  list: (ticketId: string) => $fetch<TicketTaskLinks>(linksBase(ticketId)),
  add: (ticketId: string, body: { keyOrUrl: string; connectionId?: string | null; provider?: TaskProvider; blocksClosure?: boolean }) =>
    $fetch<TicketTaskLink>(linksBase(ticketId), { method: 'POST', body }),
  create: (ticketId: string, body: { title?: string; description?: string; assignee?: string; dueAt?: string | null; connectionId?: string | null; provider?: TaskProvider; projectKey?: string; issueType?: string; blocksClosure?: boolean; priority?: TaskPriority; severity?: TaskSeverity }) =>
    $fetch<TicketTaskLink>(`${linksBase(ticketId)}/create`, { method: 'POST', body }),
  setBlocking: (ticketId: string, linkId: string, blocksClosure: boolean) =>
    $fetch<TicketTaskLink>(`${linksBase(ticketId)}/${encodeURIComponent(linkId)}`, { method: 'PATCH', body: { blocksClosure } }),
  remove: (ticketId: string, linkId: string) =>
    $fetch(`${linksBase(ticketId)}/${encodeURIComponent(linkId)}`, { method: 'DELETE' }),
  refresh: (ticketId: string, linkId?: string) =>
    $fetch<TicketTaskLinks>(linkId ? `${linksBase(ticketId)}/${encodeURIComponent(linkId)}/refresh` : `${linksBase(ticketId)}/refresh`, { method: 'POST' })
}

export interface TaskBoardListQuery {
  status?: TaskBoardStatus
  assignee?: string
  q?: string
  priority?: TaskPriority
  severity?: TaskSeverity
  linked?: boolean
  ticketId?: string
  /** manual (default), priority, severity, status, due, created, key, title. */
  sort?: string
  dir?: 'asc' | 'desc'
}

export const taskBoardApi = {
  list: (query?: TaskBoardListQuery) => $fetch<TaskBoardTask[]>('/api/tasks', { query }),
  create: (body: { title: string; description?: string; assignee?: string; dueAt?: string | null; status?: TaskBoardStatus; priority?: TaskPriority; severity?: TaskSeverity }) =>
    $fetch<TaskBoardTask>('/api/tasks', { method: 'POST', body }),
  update: (id: string, body: { title?: string; description?: string; assignee?: string; dueAt?: string | null; clearDueAt?: boolean; status?: TaskBoardStatus; priority?: TaskPriority; severity?: TaskSeverity }) =>
    $fetch<TaskBoardTask>(`/api/tasks/${encodeURIComponent(id)}`, { method: 'PUT', body }),
  move: (id: string, status: TaskBoardStatus, sortOrder?: number) =>
    $fetch<TaskBoardTask>(`/api/tasks/${encodeURIComponent(id)}/move`, { method: 'POST', body: { status, sortOrder } }),
  remove: (id: string) => $fetch(`/api/tasks/${encodeURIComponent(id)}`, { method: 'DELETE' })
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
  list: () => $fetch<TaskTrackerConnection[]>('/api/integrations/task-trackers'),
  create: (body: ConnectionInput) =>
    $fetch<{ connection: TaskTrackerConnection; webhookSecret: string }>('/api/integrations/task-trackers', { method: 'POST', body }),
  update: (id: string, body: ConnectionInput) =>
    $fetch<TaskTrackerConnection>(`/api/integrations/task-trackers/${encodeURIComponent(id)}`, { method: 'PUT', body }),
  remove: (id: string) => $fetch(`/api/integrations/task-trackers/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  test: (id: string, key?: string) =>
    $fetch<{ success: boolean; message: string }>(`/api/integrations/task-trackers/${encodeURIComponent(id)}/test`, { method: 'POST', query: key ? { key } : undefined }),
  rotateSecret: (id: string) =>
    $fetch<{ connectionId: string; webhookPath: string; secret: string }>(`/api/integrations/task-trackers/${encodeURIComponent(id)}/webhook-secret`, { method: 'POST' })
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
