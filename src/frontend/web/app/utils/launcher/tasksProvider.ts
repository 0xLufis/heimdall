import type { LauncherProvider, LauncherResult } from '~/types/launcher'
import { mentionHref } from '../taskMentions'
import type { MentionCandidate } from '../taskTracking'

/**
 * Launcher provider of the task board's tasks (Vue-free, unit-tested). Tasks are not in the global search: the
 * provider asks the mention picker's endpoint for its `task` kind (`GET /api/v1/tasks/mention-targets?kinds=task`),
 * which matches the task key and the title in the caller's tenant scope. A caller without the ticketing module, or
 * one the endpoint refuses, gets no task results (never an error row).
 */

export const TASK_MIN_QUERY_LENGTH = 2
const GLOBAL_TASK_LIMIT = 5
const SCOPED_TASK_LIMIT = 20
const RECENT_LIMIT = 10

export type TaskSearch = (query: string, limit: number, signal: AbortSignal) => Promise<MentionCandidate[]>

/** The launcher row of a task hit: title first, the key as the badge, opening the task page. */
export function taskResult(hit: MentionCandidate): LauncherResult | null {
  if (hit?.kind !== 'task' || !hit.id) return null
  const key = hit.label?.trim() || ''
  const title = hit.detail?.trim() || key
  if (!title) return null
  const route = mentionHref('task', hit.id)
  return Object.freeze({
    id: `tasks:${hit.id}`,
    providerId: 'tasks',
    kind: 'task' as const,
    title,
    subtitle: key && key !== title ? `Task ${key}` : 'Task',
    badge: key && key !== title ? key : undefined,
    icon: 'i-lucide-list-checks',
    score: 0,
    baseScore: Number.isFinite(hit.score) && hit.score > 0 ? Math.min(1, hit.score) : undefined,
    searchFields: [key, title].filter(Boolean),
    frecencyKey: `task:${hit.id}`,
    actions: [{ id: 'open', label: 'Open task', icon: 'i-lucide-arrow-right', route }]
  })
}

export function createTasksProvider(search: TaskSearch): LauncherProvider {
  return {
    id: 'tasks',
    label: 'Tasks',
    scope: 'tasks',
    remote: true,
    weight: 1,
    minQueryLength: TASK_MIN_QUERY_LENGTH,
    order: 25,
    match(query, signal, context) {
      if (!context.isModuleEnabled('ticketing')) return []
      if (query.text.length < TASK_MIN_QUERY_LENGTH) return query.scope ? context.recent('task', RECENT_LIMIT) : []
      return search(query.text, context.scoped ? SCOPED_TASK_LIMIT : GLOBAL_TASK_LIMIT, signal)
        .then(hits => hits.map(taskResult).filter((r): r is LauncherResult => !!r))
        .catch(() => [])
    }
  }
}
