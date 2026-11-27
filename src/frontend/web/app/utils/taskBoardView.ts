import { getAndonPriorityStyle } from './andonColors'
import { currentAppLocale, translate } from '~/composables/useAppI18n'
import { openBlockers, type TaskBoardStatus, type TaskBoardTask, type TaskPriority, type TaskSeverity } from './taskTracking'

/**
 * Task board view state: sort keys and comparator (mirrors `TaskBoardSort` in the backend, so the board orders cards
 * the way `GET /api/v1/tasks?sort=` and Lua `tasks.list{ sort = }` do), filters, priority / severity badges, and the
 * per-browser persistence of the chosen view.
 */

export const TASK_PRIORITIES: readonly TaskPriority[] = ['Low', 'Medium', 'High', 'Critical']
export const TASK_SEVERITIES: readonly TaskSeverity[] = ['Minor', 'Moderate', 'Major', 'Critical']

/** What each severity means on the floor (impact), shown as a hint next to the picker. */
export const SEVERITY_HINTS: Record<TaskSeverity, string> = {
  Minor: 'Cosmetic or no effect on output',
  Moderate: 'Degraded operation, a workaround exists',
  Major: 'A station or quality is significantly affected',
  Critical: 'Production stopped or a safety risk'
}

export type TaskSortKey = 'manual' | 'priority' | 'severity' | 'status' | 'due' | 'created' | 'key' | 'title'
export type TaskSortDir = 'asc' | 'desc'
export type TaskBoardViewMode = 'board' | 'list'

export const TASK_SORT_OPTIONS: ReadonlyArray<{ id: TaskSortKey; label: string }> = [
  { id: 'manual', label: 'Manual order' },
  { id: 'priority', label: 'Priority' },
  { id: 'severity', label: 'Severity' },
  { id: 'status', label: 'State' },
  { id: 'due', label: 'Due date' },
  { id: 'created', label: 'Created' },
  { id: 'key', label: 'Key' },
  { id: 'title', label: 'Title' }
]

/** Natural direction of a key: priority, severity and created are highest / newest first. */
export function naturalDir(key: TaskSortKey): TaskSortDir {
  return key === 'priority' || key === 'severity' || key === 'created' ? 'desc' : 'asc'
}

export function priorityRank(value: string | null | undefined): number {
  return TASK_PRIORITIES.indexOf(value as TaskPriority) + 1
}

export function severityRank(value: string | null | undefined): number {
  return TASK_SEVERITIES.indexOf(value as TaskSeverity) + 1
}

const STATUS_RANK: Record<TaskBoardStatus, number> = { ToDo: 1, InProgress: 2, Done: 3 }
const statusRank = (value: string) => STATUS_RANK[value as TaskBoardStatus] ?? 4

type SortableTask = Pick<TaskBoardTask, 'id' | 'taskKey' | 'title' | 'status' | 'priority' | 'severity' | 'dueAt' | 'sortOrder' | 'createdAt'>

const time = (value: string | null | undefined) => (value ? new Date(value).getTime() : Number.NaN)
const cmp = (a: number | string, b: number | string) => (a < b ? -1 : a > b ? 1 : 0)

/** Due dates ascending (or descending), undated tasks last in both directions. */
function compareDue(a: SortableTask, b: SortableTask, desc: boolean): number {
  const ta = time(a.dueAt)
  const tb = time(b.dueAt)
  const na = Number.isNaN(ta)
  const nb = Number.isNaN(tb)
  if (na || nb) return na === nb ? 0 : na ? 1 : -1
  return desc ? cmp(tb, ta) : cmp(ta, tb)
}

/**
 * A comparator for `key` / `dir` with the backend's tie-break chain: priority -> severity -> due; severity ->
 * priority -> due; status -> priority -> due; due -> priority; manual -> drag order; then creation time and id.
 */
export function taskComparator(key: TaskSortKey, dir: TaskSortDir = naturalDir(key)) {
  const desc = dir === 'desc'
  const primary = (a: SortableTask, b: SortableTask) => {
    const sign = desc ? -1 : 1
    switch (key) {
      case 'priority': return sign * cmp(priorityRank(a.priority), priorityRank(b.priority))
        || cmp(severityRank(b.severity), severityRank(a.severity)) || compareDue(a, b, false)
      case 'severity': return sign * cmp(severityRank(a.severity), severityRank(b.severity))
        || cmp(priorityRank(b.priority), priorityRank(a.priority)) || compareDue(a, b, false)
      case 'status': return sign * cmp(statusRank(a.status), statusRank(b.status))
        || cmp(priorityRank(b.priority), priorityRank(a.priority)) || compareDue(a, b, false)
      case 'due': return compareDue(a, b, desc) || cmp(priorityRank(b.priority), priorityRank(a.priority))
      case 'created': return sign * cmp(time(a.createdAt), time(b.createdAt))
      case 'key': return sign * cmp(a.taskKey ?? '', b.taskKey ?? '')
      case 'title': return sign * a.title.localeCompare(b.title)
      default: return sign * cmp(statusRank(a.status), statusRank(b.status)) || cmp(a.sortOrder, b.sortOrder)
    }
  }
  return (a: SortableTask, b: SortableTask) =>
    primary(a, b) || cmp(time(a.createdAt), time(b.createdAt)) || cmp(a.taskKey ?? '', b.taskKey ?? '') || cmp(a.id, b.id)
}

export function sortTasks<T extends SortableTask>(tasks: readonly T[], key: TaskSortKey, dir?: TaskSortDir): T[] {
  return [...tasks].sort(taskComparator(key, dir))
}

// ---------------------------------------------------------------- filters

export interface TaskBoardFilters {
  text: string
  /** '' any, '__none__' unassigned, otherwise the assignee. */
  assignee: string
  priority: '' | TaskPriority
  severity: '' | TaskSeverity
  /** '' any, 'linked' only tasks linked to a ticket, 'unlinked' only tasks without one. */
  linked: '' | 'linked' | 'unlinked'
  overdueOnly: boolean
  /** '' any, 'blocked' only tasks with a blocker that is not done, 'unblocked' the others (API `blocked=`). */
  blocked: '' | 'blocked' | 'unblocked'
  /** Only the caller's tasks ("My tasks", see {@link isMine}). */
  mine: boolean
}

/** Who "My tasks" means: the signed-in user's id, name and e-mail. */
export interface TaskBoardViewer {
  id?: string | null
  name?: string | null
  email?: string | null
}

export const UNASSIGNED = '__none__'

export function emptyFilters(): TaskBoardFilters {
  return { text: '', assignee: '', priority: '', severity: '', linked: '', overdueOnly: false, blocked: '', mine: false }
}

export function activeFilterCount(f: TaskBoardFilters): number {
  return [f.text.trim(), f.assignee, f.priority, f.severity, f.linked, f.overdueOnly ? 'y' : '', f.blocked, f.mine ? 'y' : ''].filter(Boolean).length
}

/** Open (not Done) and past its due date. */
export function isOverdue(task: Pick<TaskBoardTask, 'dueAt' | 'status'>, now = Date.now()): boolean {
  return !!task.dueAt && task.status !== 'Done' && new Date(task.dueAt).getTime() < now
}

/**
 * Whether the task is the viewer's: assigned to their user id, or (a free-text assignee from before people could be
 * assigned) whose text is their name or e-mail, case-insensitive. The overview's `mine` scope uses the same rule.
 */
export function isMine(task: Pick<TaskBoardTask, 'assignee' | 'assigneeUserId'>, viewer: TaskBoardViewer | null | undefined): boolean {
  if (!viewer?.id) return false
  if (task.assigneeUserId) return task.assigneeUserId === viewer.id
  const text = (task.assignee ?? '').trim().toLowerCase()
  if (!text) return false
  return text === (viewer.name ?? '').trim().toLowerCase() || text === (viewer.email ?? '').trim().toLowerCase()
}

/** A blocker is not done (the server's `isBlocked`; derived from `blockedBy` when an older payload lacks it). */
export function isTaskBlocked(task: Pick<TaskBoardTask, 'isBlocked' | 'blockedBy'>): boolean {
  return task.isBlocked ?? openBlockers(task).length > 0
}

export function matchesFilters(task: TaskBoardTask, f: TaskBoardFilters, now = Date.now(), viewer?: TaskBoardViewer | null): boolean {
  const q = f.text.trim().toLowerCase()
  if (q) {
    const haystack = [task.title, task.taskKey ?? '', task.description ?? '', task.assignee ?? '',
      ...(task.linkedTickets ?? []).map(l => l.ticketNumber ?? '')].join('\n').toLowerCase()
    if (!haystack.includes(q)) return false
  }
  if (f.assignee === UNASSIGNED ? !!task.assignee : f.assignee && (task.assignee ?? '').toLowerCase() !== f.assignee.toLowerCase()) return false
  if (f.priority && task.priority !== f.priority) return false
  if (f.severity && task.severity !== f.severity) return false
  const linked = (task.linkedTickets?.length ?? 0) > 0
  if (f.linked === 'linked' && !linked) return false
  if (f.linked === 'unlinked' && linked) return false
  if (f.overdueOnly && !isOverdue(task, now)) return false
  if (f.blocked === 'blocked' && !isTaskBlocked(task)) return false
  if (f.blocked === 'unblocked' && isTaskBlocked(task)) return false
  if (f.mine && !isMine(task, viewer)) return false
  return true
}

/**
 * Tasks `task` may wait for: board tasks of the same organisation except itself, its current blockers and the tasks
 * already waiting for it (those would close a loop at once; longer loops are refused by the server).
 */
export function blockerCandidates(task: Pick<TaskBoardTask, 'id' | 'organizationId' | 'blockedBy' | 'blocks'>, tasks: readonly TaskBoardTask[]): TaskBoardTask[] {
  const excluded = new Set([task.id, ...(task.blockedBy ?? []).map(b => b.id), ...(task.blocks ?? []).map(b => b.id)])
  return tasks
    .filter(t => !excluded.has(t.id) && (t.organizationId ?? null) === (task.organizationId ?? null))
    .sort((a, b) => (a.taskKey ?? '').localeCompare(b.taskKey ?? '') || a.title.localeCompare(b.title))
}

/** Distinct assignees, alphabetical (case-insensitive). */
export function assigneesOf(tasks: readonly TaskBoardTask[]): string[] {
  const seen = new Map<string, string>()
  for (const t of tasks) if (t.assignee && !seen.has(t.assignee.toLowerCase())) seen.set(t.assignee.toLowerCase(), t.assignee)
  return [...seen.values()].sort((a, b) => a.localeCompare(b))
}

// ---------------------------------------------------------------- badges

export interface LevelBadge {
  /** Visible text: the level itself in the current language (color is never the only signal). */
  label: string
  /** Accessible name / tooltip: "Priority: High". */
  title: string
  className: string
}

export function priorityBadge(priority: string | null | undefined): LevelBadge {
  const value = (TASK_PRIORITIES as readonly string[]).includes(priority ?? '') ? priority! : 'Medium'
  const label = translate(currentAppLocale(), `tickets.priority.${value}`)
  return { label, title: translate(currentAppLocale(), 'tasks.rules.priorityTitle', { priority: label }), className: getAndonPriorityStyle(value).badgeClass }
}

export function severityBadge(severity: string | null | undefined): LevelBadge {
  const value = (TASK_SEVERITIES as readonly string[]).includes(severity ?? '') ? severity as TaskSeverity : 'Moderate'
  const className = {
    Critical: 'bg-fuchsia-500/15 text-fuchsia-800 dark:text-fuchsia-300 border border-fuchsia-500/40 font-semibold',
    Major: 'bg-orange-500/15 text-orange-800 dark:text-orange-300 border border-orange-500/30 font-bold',
    Moderate: 'bg-sky-500/10 text-sky-800 dark:text-sky-300 border border-sky-500/30 font-medium',
    Minor: 'bg-muted text-muted-foreground border border-border font-medium'
  }[value]
  const locale = currentAppLocale()
  const label = translate(locale, `tickets.taskSeverity.${value}`)
  return { label, title: translate(locale, 'tasks.rules.severityTitle', { severity: label, hint: translate(locale, `tickets.taskSeverityHint.${value}`) }), className }
}

// ---------------------------------------------------------------- persistence

export interface TaskBoardViewPrefs {
  view: TaskBoardViewMode
  sort: TaskSortKey
  dir: TaskSortDir
}

export const TASK_BOARD_PREFS_KEY = 'heimdall.taskBoard.view'
export const DEFAULT_VIEW_PREFS: TaskBoardViewPrefs = { view: 'board', sort: 'manual', dir: 'asc' }

const isSortKey = (v: unknown): v is TaskSortKey => TASK_SORT_OPTIONS.some(o => o.id === v)

/** Prefs from a loose source (URL query, stored JSON); invalid parts fall back to `base`. */
export function parseViewPrefs(source: Record<string, unknown> | null | undefined, base: TaskBoardViewPrefs = DEFAULT_VIEW_PREFS): TaskBoardViewPrefs {
  const view = source?.view === 'list' || source?.view === 'board' ? source.view : base.view
  const rawSort = source?.sort === 'state' ? 'status' : source?.sort
  const sort = isSortKey(rawSort) ? rawSort : base.sort
  const dir = source?.dir === 'asc' || source?.dir === 'desc' ? source.dir : isSortKey(rawSort) ? naturalDir(sort) : base.dir
  return { view, sort, dir }
}

export function loadViewPrefs(): TaskBoardViewPrefs {
  try {
    const raw = typeof window !== 'undefined' ? window.localStorage?.getItem(TASK_BOARD_PREFS_KEY) : null
    return raw ? parseViewPrefs(JSON.parse(raw) as Record<string, unknown>) : { ...DEFAULT_VIEW_PREFS }
  } catch {
    return { ...DEFAULT_VIEW_PREFS }
  }
}

export function saveViewPrefs(prefs: TaskBoardViewPrefs): void {
  try {
    if (typeof window !== 'undefined') window.localStorage?.setItem(TASK_BOARD_PREFS_KEY, JSON.stringify(prefs))
  } catch {
    // Storage blocked (private mode, quota): the URL still carries the view.
  }
}
