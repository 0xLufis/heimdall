import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref as stateRef } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import { createChangeCoalescer, normalizeTaskBoardChange, type TaskBoardChangeBatch } from '~/utils/taskBoardLive'
import { isPersonGroup, overviewGroupLink, parseOverviewQuery } from '~/utils/taskOverview'
import type { MaintenanceEvent } from '~/types/maintenance'
import type { TaskBoardOverview, TaskBoardTask } from '~/utils/taskTracking'

/** The organisational overview page and the live updates (hub TaskBoardChanged) of the board, task page and overview. */
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }))
const hub = vi.hoisted(() => ({ listeners: new Set<(e: any) => void>() }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), toast) }))
vi.mock('~/services/maintenance', () => ({
  getMaintenanceService: () => ({ subscribeToEvents: (l: (e: any) => void) => { hub.listeners.add(l); return () => hub.listeners.delete(l) } })
}))
const emitChange = (taskBoardChange: Record<string, unknown>) => {
  const event: MaintenanceEvent = { type: 'TaskBoardChanged', taskBoardChange: taskBoardChange as any, timestamp: new Date().toISOString() }
  for (const l of hub.listeners) l(event)
}

const ID = (n: number) => `7b0f3b0e-0000-4000-8000-${String(n).padStart(12, '0')}`
function task(n: number, overrides: Partial<TaskBoardTask> = {}): TaskBoardTask {
  return {
    id: ID(n), taskKey: `TASK-00000${n}`, title: `Task ${n}`, description: null, status: 'ToDo', priority: 'Medium', severity: 'Moderate',
    assignee: null, dueAt: null, sortOrder: n, organizationId: 'org-1', createdBy: 'tech', createdAt: '2026-11-14T08:00:00Z',
    updatedAt: '2026-11-14T08:00:00Z', completedAt: null, linkedTickets: [], assigneeUserId: null, blockedBy: [], blocks: [], isBlocked: false,
    mentions: [], unresolvedMentions: [], commentCount: 0, ...overrides
  }
}
const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (p, { slots }) => () => h('a', { href: p.to }, slots.default?.()) })

describe('coalescing TaskBoardChanged', () => {
  afterEach(() => vi.useRealTimers())

  it('normalizes the payload and ignores one without a task id', () => {
    expect(normalizeTaskBoardChange({ TaskId: ID(1).toUpperCase(), Change: 'Blockers', RelatedTaskIds: [ID(2)] }))
      .toEqual({ taskId: ID(1), taskKey: null, change: 'blockers', relatedTaskIds: [ID(2)] })
    expect(normalizeTaskBoardChange({ taskId: ID(1), change: 'exploded' })!.change).toBe('updated')
    expect(normalizeTaskBoardChange({ change: 'updated' })).toBeNull()
  })

  it('hands a burst over once, with related, created, deleted and comment ids', () => {
    vi.useFakeTimers()
    const batches: TaskBoardChangeBatch[] = []
    const c = createChangeCoalescer(b => batches.push(b), 400)
    c.push({ taskId: ID(1), taskKey: null, change: 'blockers', relatedTaskIds: [ID(2)] })
    c.push({ taskId: ID(3), taskKey: null, change: 'created', relatedTaskIds: [] })
    c.push({ taskId: ID(3), taskKey: null, change: 'deleted', relatedTaskIds: [ID(4)] })
    c.push({ taskId: ID(1), taskKey: null, change: 'comments', relatedTaskIds: [] })
    vi.advanceTimersByTime(399)
    expect(batches).toHaveLength(0)
    vi.advanceTimersByTime(1)
    expect(batches).toHaveLength(1)
    expect([...batches[0]!.ids].sort()).toEqual([ID(1), ID(2), ID(3), ID(4)])
    expect([...batches[0]!.deleted]).toEqual([ID(3)])
    expect(batches[0]!.created.size).toBe(0)
    expect([...batches[0]!.comments]).toEqual([ID(1)])
    expect(batches[0]!.events).toBe(4)
    // A steady stream still flushes once per window; cancel drops a pending batch.
    c.push({ taskId: ID(5), taskKey: null, change: 'updated', relatedTaskIds: [] })
    c.cancel()
    vi.advanceTimersByTime(1000)
    expect(batches).toHaveLength(1)
  })
})

describe('the maintenance hub client', () => {
  it('registers TaskBoardChanged and passes it on as a maintenance event', async () => {
    const { HeimdallSignalRMaintenanceProvider } = await import('~/services/maintenance/HeimdallSignalRMaintenanceProvider')
    const provider = new HeimdallSignalRMaintenanceProvider('http://localhost:5099/hubs/maintenance')
    const methods = (provider as any).hubConnection?._methods as Record<string, Array<(...args: unknown[]) => void>>
    expect(Object.keys(methods)).toContain('taskboardchanged')
    const seen: MaintenanceEvent[] = []
    provider.subscribeToEvents(e => seen.push(e))
    methods.taskboardchanged![0]!({ taskId: ID(1), taskKey: 'TASK-000001', change: 'moved', relatedTaskIds: [] })
    expect(seen[0]).toMatchObject({ type: 'TaskBoardChanged', taskBoardChange: { taskId: ID(1), taskKey: 'TASK-000001' } })
    await (provider as any).hubConnection?.stop?.().catch?.(() => {})
  })
})

describe('overview helpers', () => {
  it('reads scope and grouping from the URL with defaults', () => {
    expect(parseOverviewQuery({})).toEqual({ scope: 'team', groupBy: 'assignee' })
    expect(parseOverviewQuery({ scope: 'organisation', groupBy: 'status' })).toEqual({ scope: 'organization', groupBy: 'status' })
    expect(parseOverviewQuery({ scope: 'galaxy', groupBy: 'mood' })).toEqual({ scope: 'team', groupBy: 'assignee' })
  })
  it('links people and personnel groups, not free text, columns or catch-alls', () => {
    expect(overviewGroupLink({ key: 'u-ada' }, 'assignee')).toBe('/dashboard/users/u-ada')
    expect(overviewGroupLink({ key: 'name:Night shift' }, 'assignee')).toBeNull()
    expect(overviewGroupLink({ key: null }, 'assignee')).toBeNull()
    expect(overviewGroupLink({ key: 'g-1' }, 'personnelGroup')).toBe('/dashboard/personnel-groups/g-1')
    expect(overviewGroupLink({ key: 'ToDo' }, 'status')).toBeNull()
    expect(isPersonGroup({ key: 'u-ada' }, 'assignee')).toBe(true)
    expect(isPersonGroup({ key: 'name:x' }, 'assignee')).toBe(false)
  })
})

const counts = (o: Partial<Record<string, number>> = {}) => ({ total: 0, toDo: 0, inProgress: 0, done: 0, open: 0, overdue: 0, dueSoon: 0, blocked: 0, unassigned: 0, ...o })
const overviewAnswer = (scope = 'team', groupBy = 'assignee'): TaskBoardOverview => ({
  scope: scope as any, groupBy: groupBy as any, generatedAt: '2026-11-23T09:00:00Z', dueSoonDays: 3,
  people: scope === 'organization' ? [] : [{ userId: 'u-ada', name: 'Ada Lovelace' }, { userId: 'u-bob', name: 'Bob Builder' }],
  totals: counts({ total: 3, toDo: 2, inProgress: 1, open: 3, overdue: 1, dueSoon: 1, blocked: 1 }),
  groups: [
    { key: 'u-ada', label: 'Ada Lovelace', counts: counts({ total: 2, toDo: 1, inProgress: 1, open: 2, overdue: 1 }), openTasksTruncated: true,
      openTasks: [{ id: ID(3), key: 'TASK-000003', title: 'Replace bearing', status: 'ToDo', priority: 'High', severity: 'Major', assignee: 'Ada Lovelace', assigneeUserId: 'u-ada', dueAt: '2026-11-22T00:00:00Z', isOverdue: true, isDueSoon: false, isBlocked: true }] },
    { key: null, label: 'Unassigned', counts: counts({ total: 1, toDo: 1, open: 1, unassigned: 1 }), openTasksTruncated: false, openTasks: [] }
  ],
  truncated: false
})

async function mountAt(path: string, page: () => Promise<any>) {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dashboard/tasks/overview', component: { render: () => null } }, { path: '/dashboard/tasks/:id', component: { render: () => null } }, { path: '/:p(.*)*', component: { render: () => null } }] })
  await router.push(path)
  await router.isReady()
  const wrapper = mount((await page()).default, { global: { plugins: [router], stubs: { NuxtLink, Icon: true } } })
  await flushPromises()
  return { wrapper, router }
}
const overviewPage = () => import('~/pages/dashboard/tasks/overview.vue')

describe('overview page /dashboard/tasks/overview', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  let answer: () => Promise<TaskBoardOverview>
  beforeEach(() => {
    hub.listeners.clear()
    vi.stubGlobal('definePageMeta', vi.fn())
    // useOrganizationNames (organisation names on the task page) keeps its cache in useState.
    vi.stubGlobal('useState', (_key: string, init?: () => unknown) => stateRef(init ? init() : undefined))
    vi.stubGlobal('useHead', vi.fn())
    answer = async () => overviewAnswer()
    fetchMock = vi.fn(async (url: string, options?: { query?: any }) => {
      if (url === '/api/v1/tasks/overview') return { ...(await answer()), scope: options?.query?.scope, groupBy: options?.query?.groupBy }
      throw new Error(`unexpected ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
  })

  it('shows totals, groups with their open tasks and links, and says what "team" means', { timeout: 30000 }, async () => {
    const { wrapper } = await mountAt('/dashboard/tasks/overview', overviewPage)
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/tasks/overview', { query: { scope: 'team', groupBy: 'assignee' } })
    expect(wrapper.find('[data-testid="task-overview-total-open"]').text()).toBe('3')
    expect(wrapper.find('[data-testid="task-overview-total-blocked"]').text()).toBe('1')
    expect(wrapper.find('[data-testid="task-overview-scope-hint"]').text()).toContain('shares a personnel group with you')
    expect(wrapper.find('[data-testid="task-overview-people"]').text()).toContain('Ada Lovelace, Bob Builder')
    const ada = wrapper.find('[data-testid="task-overview-group-u-ada"]')
    expect(ada.findAll('a').map(a => a.attributes('href'))).toEqual(['/dashboard/users/u-ada', '/dashboard/tasks/TASK-000003', '/dashboard/tasks/TASK-000003'])
    expect(ada.text()).toContain('Overdue')
    expect(ada.text()).toContain('Blocked')
    expect(ada.text()).toContain('The 1 most pressing of 2 open tasks')
    expect(wrapper.find('[data-testid="task-overview-group-none"]').text()).toContain('No open tasks.')
    expect(wrapper.find('[data-testid="task-board-nav-board"]').attributes('href')).toBe('/dashboard/tasks?view=board')
  })

  it('switches scope and grouping through the URL', async () => {
    const { wrapper, router } = await mountAt('/dashboard/tasks/overview', overviewPage)
    await wrapper.find('[data-testid="task-overview-scope-organization"]').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query).toMatchObject({ scope: 'organization', groupBy: 'assignee' })
    expect(fetchMock).toHaveBeenLastCalledWith('/api/v1/tasks/overview', { query: { scope: 'organization', groupBy: 'assignee' } })
    await wrapper.find('[data-testid="task-overview-group-personnelGroup"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenLastCalledWith('/api/v1/tasks/overview', { query: { scope: 'organization', groupBy: 'personnelGroup' } })
  })

  it('has an empty and an error state', async () => {
    answer = async () => ({ ...overviewAnswer('mine'), people: [], totals: counts(), groups: [] })
    const empty = await mountAt('/dashboard/tasks/overview?scope=mine', overviewPage)
    expect(empty.wrapper.find('[data-testid="task-overview-empty"]').text()).toContain('No task is assigned to you.')

    answer = async () => { throw Object.assign(new Error('400'), { statusCode: 400, data: { message: 'The mine and team overviews need a signed-in user.' } }) }
    const failed = await mountAt('/dashboard/tasks/overview?scope=team', overviewPage)
    expect(failed.wrapper.find('[data-page-state="error"]').text()).toContain('need a signed-in user')
  })

  it('re-reads once after a burst of board changes', async () => {
    await mountAt('/dashboard/tasks/overview', overviewPage)
    const before = fetchMock.mock.calls.length
    vi.useFakeTimers()
    for (let i = 1; i <= 5; i++) emitChange({ taskId: ID(i), change: 'updated', relatedTaskIds: [] })
    await vi.advanceTimersByTimeAsync(1600)
    vi.useRealTimers()
    await flushPromises()
    expect(fetchMock.mock.calls.length).toBe(before + 1)
  })
})

describe('live updates of the board and the task page', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  let board: TaskBoardTask[]
  let comments: number
  beforeEach(() => {
    hub.listeners.clear()
    vi.stubGlobal('definePageMeta', vi.fn())
    // useOrganizationNames (organisation names on the task page) keeps its cache in useState.
    vi.stubGlobal('useState', (_key: string, init?: () => unknown) => stateRef(init ? init() : undefined))
    vi.stubGlobal('useHead', vi.fn())
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => store.set(k, v) })
    board = [task(1), task(2), task(3)]
    comments = 0
    fetchMock = vi.fn(async (url: string, options?: { method?: string }) => {
      const method = options?.method ?? 'GET'
      if (url === '/api/v1/tasks' && method === 'GET') return board.map(t => ({ ...t }))
      if (url === '/api/users') return { success: true, users: [] }
      if (/\/comments$/.test(url)) { comments++; return [] }
      const one = /^\/api\/v1\/tasks\/([^/]+)$/.exec(url)
      if (one && method === 'GET') {
        const t = board.find(x => x.id === one[1])
        if (!t) throw Object.assign(new Error('404'), { statusCode: 404 })
        return { ...t }
      }
      throw new Error(`unexpected ${method} ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
  })

  /** The coalescing window passes (fake timers are installed before the events, so the window's timer is fake). */
  const settle = async (ms: number) => {
    await vi.advanceTimersByTimeAsync(ms)
    vi.useRealTimers()
    await flushPromises()
  }
  const getsOf = (id: string) => fetchMock.mock.calls.filter(([url, o]) => url === `/api/v1/tasks/${id}` && !o?.method).length

  it('board: re-reads each named task once per burst, adds new ones, drops deleted ones', { timeout: 30000 }, async () => {
    const { wrapper } = await mountAt('/dashboard/tasks', () => import('~/pages/dashboard/tasks/index.vue'))
    board[0] = task(1, { title: 'Renamed remotely', status: 'InProgress' })
    board.push(task(4))
    board.splice(2, 1) // TASK-000003 is gone
    vi.useFakeTimers()
    emitChange({ taskId: ID(1), change: 'updated', relatedTaskIds: [] })
    emitChange({ taskId: ID(1), change: 'blockers', relatedTaskIds: [ID(2)] })
    emitChange({ taskId: ID(4), change: 'created', relatedTaskIds: [] })
    emitChange({ taskId: ID(3), change: 'deleted', relatedTaskIds: [] })
    await settle(450)
    expect(getsOf(ID(1))).toBe(1)
    expect(getsOf(ID(2))).toBe(1)
    expect(getsOf(ID(3))).toBe(0)
    expect(wrapper.find('[data-testid="task-column-InProgress"]').text()).toContain('Renamed remotely')
    expect(wrapper.find('[data-testid="task-card-TASK-000004"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="task-card-TASK-000003"]').exists()).toBe(false)
  })

  it('board: a large burst reloads the list once instead of one request per task', async () => {
    await mountAt('/dashboard/tasks', () => import('~/pages/dashboard/tasks/index.vue'))
    const lists = () => fetchMock.mock.calls.filter(([url, o]) => url === '/api/v1/tasks' && !o?.method).length
    const before = lists()
    vi.useFakeTimers()
    for (let i = 10; i < 40; i++) emitChange({ taskId: ID(i), change: 'updated', relatedTaskIds: [] })
    await settle(450)
    expect(lists()).toBe(before + 1)
    expect(fetchMock.mock.calls.filter(([url]) => /^\/api\/v1\/tasks\/[^/]+$/.test(url)).length).toBe(0)
  })

  it('task page: a comment change re-reads the thread, a remote edit refreshes the untouched form', async () => {
    const { wrapper } = await mountAt('/dashboard/tasks/TASK-000001', () => import('~/pages/dashboard/tasks/[id].vue'))
    expect(comments).toBe(1)
    board[0] = task(1, { title: 'Renamed remotely', commentCount: 1 })
    vi.useFakeTimers()
    emitChange({ taskId: ID(1), change: 'comments', relatedTaskIds: [] })
    await settle(450)
    expect(comments).toBe(2)
    expect((wrapper.find('#task-title').element as HTMLInputElement).value).toBe('Renamed remotely')
  })
})
