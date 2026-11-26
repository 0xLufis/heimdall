import { describe, it, expect, vi } from 'vitest'
import { createLauncherEngine } from '~/utils/launcher/launcherEngine'
import { createTasksProvider, taskResult } from '~/utils/launcher/tasksProvider'
import { detectScopeKeyword } from '~/utils/launcher/launcherQuery'
import type { MentionCandidate } from '~/utils/taskTracking'
import type { LauncherMatchContext } from '~/types/launcher'

/** Flow review r9 E7: Ctrl+K finds board tasks by key and by title (the mention picker's tenant-scoped task search). */
const hit = (over: Partial<MentionCandidate> = {}): MentionCandidate => ({
  kind: 'task', id: 'e04c1921-a5ad-4e19-aeb4-51b6ed4bb5fa', label: 'TASK-000025', detail: 'uirev2 Replace dispense nozzle on OP030',
  url: null, score: 1, token: '@[TASK-000025](task:e04c1921-a5ad-4e19-aeb4-51b6ed4bb5fa)', ...over
})
const context = (over: Partial<LauncherMatchContext> = {}): LauncherMatchContext => ({
  currentRoute: '/dashboard/overview', origin: '', userName: 'Ada', isModuleEnabled: () => true, frecency: () => 0, recent: () => [], scoped: false, ...over
})

describe('launcher: tasks (E7)', () => {
  it('maps a task hit to a row that opens the task page', () => {
    const r = taskResult(hit())!
    expect(r).toMatchObject({ kind: 'task', title: 'uirev2 Replace dispense nozzle on OP030', badge: 'TASK-000025', providerId: 'tasks' })
    expect(r.actions[0]!.route).toBe('/dashboard/tasks/e04c1921-a5ad-4e19-aeb4-51b6ed4bb5fa')
    expect(r.searchFields).toEqual(['TASK-000025', 'uirev2 Replace dispense nozzle on OP030'])
    expect(taskResult(hit({ kind: 'ticket' }))).toBeNull()
  })

  it('asks the task search with the query and returns nothing on a refusal or without the ticketing module', async () => {
    const search = vi.fn(async () => [hit()])
    const provider = createTasksProvider(search)
    const signal = new AbortController().signal
    const rows = await provider.match({ raw: 'TASK-000025', text: 'TASK-000025', scope: null }, signal, context())
    expect(search).toHaveBeenCalledWith('TASK-000025', 5, signal)
    expect((rows as any[]).map(r => r.badge)).toEqual(['TASK-000025'])
    expect(await provider.match({ raw: 'x', text: 'x', scope: null }, signal, context())).toEqual([])
    expect(await provider.match({ raw: 'nozzle', text: 'nozzle', scope: null }, signal, context({ isModuleEnabled: () => false }))).toEqual([])
    const refused = createTasksProvider(async () => { throw new Error('403') })
    expect(await refused.match({ raw: 'nozzle', text: 'nozzle', scope: null }, signal, context())).toEqual([])
  })

  it('has the k keyword', () => {
    expect(detectScopeKeyword('k nozzle')).toEqual({ scope: 'tasks', rest: 'nozzle' })
  })

  it('finds a task by key and by a word of its title through the engine', async () => {
    const provider = createTasksProvider(async (q: string) => [hit()].filter(h => `${h.label} ${h.detail}`.toLowerCase().includes(q.toLowerCase())))
    for (const text of ['TASK-000025', 'nozzle']) {
      const queue: Array<() => void> = []
      const states: any[] = []
      const engine = createLauncherEngine({
        providers: () => [provider],
        context: () => context(),
        onChange: (st: any) => states.push(st),
        setTimer: (fn: () => void) => { queue.push(fn); return queue.length },
        clearTimer: () => { queue.length = 0 }
      })
      engine.setQuery({ raw: text, text, scope: null })
      queue.splice(0).forEach(f => f())
      await new Promise(r => setTimeout(r, 0))
      expect(states.at(-1).groups[0].results.map((r: any) => r.id)).toEqual(['tasks:e04c1921-a5ad-4e19-aeb4-51b6ed4bb5fa'])
    }
  })
})
