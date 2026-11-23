import { groupPath } from './entityLinks'
import type { TaskOverviewCounts, TaskOverviewGroup, TaskOverviewGroupBy, TaskOverviewScope } from './taskTracking'

/**
 * The organisational overview of the task board (`GET /api/tasks/overview`): its scope and grouping choices, the
 * counts it shows with what each means, and the link of a group. Vue-free and unit-tested.
 */

export const OVERVIEW_SCOPES: ReadonlyArray<{ value: TaskOverviewScope; label: string; hint: string }> = [
  { value: 'mine', label: 'Mine', hint: 'Tasks assigned to you (or, assigned as text, to your name or e-mail).' },
  {
    value: 'team',
    label: 'Team',
    hint: 'Your tasks and those of everyone who shares a personnel group with you: a shift or group leader sees the crew of each group they belong to, a technician their colleagues. Heimdall has no reporting line, so the team is defined by personnel groups.'
  },
  { value: 'organization', label: 'Organisation', hint: 'Every task of the organisation you can see on the board.' }
]

export const OVERVIEW_GROUPINGS: ReadonlyArray<{ value: TaskOverviewGroupBy; label: string }> = [
  { value: 'assignee', label: 'Assignee' },
  { value: 'personnelGroup', label: 'Personnel group' },
  { value: 'status', label: 'Status' }
]

/** The counts in the order shown, with what each means (tooltip) and whether a non-zero value is a warning. */
export const OVERVIEW_COUNTS: ReadonlyArray<{ key: keyof TaskOverviewCounts; label: string; title: string; warn?: boolean }> = [
  { key: 'open', label: 'Open', title: 'Not done (to do or in progress)' },
  { key: 'toDo', label: 'To do', title: 'In the To do column' },
  { key: 'inProgress', label: 'In progress', title: 'In the In progress column' },
  { key: 'done', label: 'Done', title: 'In the Done column' },
  { key: 'overdue', label: 'Overdue', title: 'Open, due date in the past', warn: true },
  { key: 'dueSoon', label: 'Due soon', title: 'Open, due within the next days (not overdue)', warn: true },
  { key: 'blocked', label: 'Blocked', title: 'Open, waiting for a blocker that is not done', warn: true },
  { key: 'unassigned', label: 'Unassigned', title: 'Open, nobody assigned', warn: true }
]

const isScope = (v: unknown): v is TaskOverviewScope => OVERVIEW_SCOPES.some(s => s.value === v)
const isGrouping = (v: unknown): v is TaskOverviewGroupBy => OVERVIEW_GROUPINGS.some(g => g.value === v)

/** Scope and grouping from the URL query; anything else falls back to the defaults: team, by assignee. */
export function parseOverviewQuery(query: Record<string, unknown>): { scope: TaskOverviewScope; groupBy: TaskOverviewGroupBy } {
  const scope = query.scope === 'organisation' ? 'organization' : query.scope
  return { scope: isScope(scope) ? scope : 'team', groupBy: isGrouping(query.groupBy) ? query.groupBy : 'assignee' }
}

/** Where a group's heading links: a personnel group's page, a person's profile; free text, status and catch-alls: nowhere. */
export function overviewGroupLink(group: Pick<TaskOverviewGroup, 'key'>, groupBy: TaskOverviewGroupBy): string | null {
  if (!group.key) return null
  if (groupBy === 'personnelGroup') return groupPath('personnel-group', group.key)
  if (groupBy === 'assignee' && !group.key.startsWith('name:')) return `/dashboard/users/${encodeURIComponent(group.key)}`
  return null
}

/** The group is a person of the directory (avatar), not free text or a catch-all. */
export function isPersonGroup(group: Pick<TaskOverviewGroup, 'key'>, groupBy: TaskOverviewGroupBy): boolean {
  return groupBy === 'assignee' && !!group.key && !group.key.startsWith('name:')
}
