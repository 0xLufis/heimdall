import type { TaskBoardChangeEvent } from '~/types/maintenance'

/**
 * Live updates of the task board: the hub's `TaskBoardChanged` events (ids only) are collected for a short window
 * and handed over as one batch, so a burst (a Lua script moving 50 tasks, a drag that also changes linked tickets)
 * becomes one refresh instead of one request per message. Vue-free and unit-tested; `useTaskBoardLive` subscribes.
 */

export interface TaskBoardChangeBatch {
  /** Every task named (changed, related, created, deleted). */
  ids: Set<string>
  /** Tasks that no longer exist. */
  deleted: Set<string>
  /** New tasks. */
  created: Set<string>
  /** Tasks whose comment thread changed. */
  comments: Set<string>
  /** Events in the batch. */
  events: number
}

const CHANGES = new Set(['created', 'updated', 'deleted', 'blockers', 'comments'])

/** The event as sent (camelCase), or null for a payload without a task id. */
export function normalizeTaskBoardChange(raw: unknown): TaskBoardChangeEvent | null {
  const r = raw as Record<string, unknown> | null | undefined
  const taskId = r?.taskId ?? r?.TaskId
  if (typeof taskId !== 'string' || !taskId) return null
  const change = String(r?.change ?? r?.Change ?? 'updated').toLowerCase()
  const related = r?.relatedTaskIds ?? r?.RelatedTaskIds
  return {
    taskId: taskId.toLowerCase(),
    taskKey: typeof (r?.taskKey ?? r?.TaskKey) === 'string' ? String(r?.taskKey ?? r?.TaskKey) : null,
    change: (CHANGES.has(change) ? change : 'updated') as TaskBoardChangeEvent['change'],
    relatedTaskIds: Array.isArray(related) ? related.filter((x): x is string => typeof x === 'string').map(x => x.toLowerCase()) : []
  }
}

export interface ChangeCoalescer {
  push: (event: TaskBoardChangeEvent) => void
  /** Drops a pending batch (unmount). */
  cancel: () => void
}

/**
 * Collects events from the first one of a burst for `delayMs` (a fixed window, so a steady stream still flushes) and
 * calls `flush` once with everything seen. A task deleted in the window is not also reported as created / changed.
 */
export function createChangeCoalescer(flush: (batch: TaskBoardChangeBatch) => void, delayMs = 400): ChangeCoalescer {
  let batch: TaskBoardChangeBatch | null = null
  let timer: ReturnType<typeof setTimeout> | null = null
  const emit = () => {
    timer = null
    const done = batch
    batch = null
    if (done) flush(done)
  }
  return {
    push(event) {
      batch ??= { ids: new Set(), deleted: new Set(), created: new Set(), comments: new Set(), events: 0 }
      batch.events++
      batch.ids.add(event.taskId)
      for (const id of event.relatedTaskIds) batch.ids.add(id)
      if (event.change === 'deleted') {
        batch.deleted.add(event.taskId)
        batch.created.delete(event.taskId)
      } else if (event.change === 'created') {
        batch.created.add(event.taskId)
      } else if (event.change === 'comments') {
        batch.comments.add(event.taskId)
      }
      timer ??= setTimeout(emit, delayMs)
    },
    cancel() {
      if (timer) clearTimeout(timer)
      timer = null
      batch = null
    }
  }
}

/** Past this many tasks in one batch the board reloads the list instead of re-reading each task. */
export const LIVE_RELOAD_THRESHOLD = 20
