import { getMaintenanceService } from '~/services/maintenance'
import { createChangeCoalescer, normalizeTaskBoardChange, type TaskBoardChangeBatch } from '~/utils/taskBoardLive'

/**
 * Calls `onBatch` with the task board changes the maintenance hub announces (`TaskBoardChanged`), coalesced over
 * `delayMs` (`utils/taskBoardLive.ts`). Returns `stop()` for unmount. A no-op without a hub (server render, tests).
 */
export function useTaskBoardLive(onBatch: (batch: TaskBoardChangeBatch) => void, options: { delayMs?: number } = {}): { stop: () => void } {
  const coalescer = createChangeCoalescer(onBatch, options.delayMs ?? 400)
  let unsubscribe: () => void = () => {}
  if (typeof window !== 'undefined') {
    try {
      unsubscribe = getMaintenanceService().subscribeToEvents((event) => {
        if (event.type !== 'TaskBoardChanged') return
        const change = normalizeTaskBoardChange(event.taskBoardChange)
        if (change) coalescer.push(change)
      })
    } catch {
      // No hub: the pages keep their Refresh buttons.
    }
  }
  return {
    stop() {
      unsubscribe()
      coalescer.cancel()
    }
  }
}
