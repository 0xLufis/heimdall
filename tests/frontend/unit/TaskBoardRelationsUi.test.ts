import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref as stateRef } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import { blockerCandidates, emptyFilters, isMine, isTaskBlocked, matchesFilters } from '~/utils/taskBoardView'
import { doneRefusalReason, taskBlockedError, taskMoveErrorMessage, type TaskBoardTask, type TaskRef } from '~/utils/taskTracking'

/**
 * Task board relations in the web app: blockers (badge, filter, picker, the Done refusal before and after the server's
 * 409 TaskBlocked), the assignee as a person ("My tasks") on the board and the task page.
 */
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), toast) }))
vi.mock('~/services/maintenance', () => ({ getMaintenanceService: () => ({ subscribeToEvents: () => () => {} }) }))

const ID = (n: number) => `7b0f3b0e-0000-4000-8000-${String(n).padStart(12, '0')}`
const ref = (n: number, status: TaskRef['status'] = 'ToDo'): TaskRef => ({ id: ID(n), key: `TASK-00000${n}`, title: `Task ${n}`, status, assignee: null })

function task(n: number, overrides: Partial<TaskBoardTask> = {}): TaskBoardTask {
  return {
    id: ID(n), taskKey: `TASK-00000${n}`, title: `Task ${n}`, description: null, status: 'ToDo', priority: 'Medium', severity: 'Moderate',
    assignee: null, dueAt: null, sortOrder: n, organizationId: 'org-1', createdBy: 'tech', createdAt: '2026-11-14T08:00:00Z',
    updatedAt: '2026-11-14T08:00:00Z', completedAt: null, linkedTickets: [], assigneeUserId: null, blockedBy: [], blocks: [], isBlocked: false,
    mentions: [], unresolvedMentions: [], commentCount: 0, ...overrides
  }
}

const blocked409 = (openBlockers: TaskRef[]) => Object.assign(new Error('409'), {
  statusCode: 409,
  data: { code: 2009, codeName: 'TaskBlocked', message: 'TASK-000002 cannot be done while its blocker TASK-000001 (InProgress) is not done.', taskId: ID(2), taskKey: 'TASK-000002', openBlockers }
})

describe('blocker rules in the client', () => {
  it('names the open blockers that refuse Done, and nothing for an unblocked task', () => {
    const t = task(2, { isBlocked: true, blockedBy: [ref(1, 'InProgress'), ref(3, 'Done')] })
    expect(doneRefusalReason(t)).toBe('TASK-000002 cannot be done while its blocker TASK-000001 (In progress) is not done.')
    expect(doneRefusalReason(task(4, { blockedBy: [ref(3, 'Done')] }))).toBeNull()
    expect(doneRefusalReason(task(5, { isBlocked: true, blockedBy: [ref(1), ref(3)] }))).toContain('its blockers TASK-000001 (To do), TASK-000003 (To do) are not done')
  })

  it('reads a 409 TaskBlocked and names its open blockers; other errors keep the server message', () => {
    const err = blocked409([ref(1, 'InProgress')])
    expect(taskBlockedError(err)?.openBlockers).toHaveLength(1)
    expect(taskMoveErrorMessage(err)).toBe('TASK-000002 cannot be done while its blocker TASK-000001 (In progress) is not done.')
    const cycle = Object.assign(new Error('409'), { statusCode: 409, data: { codeName: 'TaskDependencyCycle', message: 'TASK-000001 already waits for TASK-000002.' } })
    expect(taskBlockedError(cycle)).toBeNull()
    expect(taskMoveErrorMessage(cycle)).toBe('TASK-000001 already waits for TASK-000002.')
  })

  it('offers as blockers the same organisation\'s other tasks, not itself, its blockers or the tasks waiting for it', () => {
    const me = task(1, { blockedBy: [ref(2)], blocks: [ref(3)] })
    const all = [me, task(2), task(3), task(4), task(5, { organizationId: 'org-2' }), task(6)]
    expect(blockerCandidates(me, all).map(t => t.taskKey)).toEqual(['TASK-000004', 'TASK-000006'])
  })

  it('filters blocked / not blocked tasks and "My tasks" (user id, or the legacy text naming me)', () => {
    const viewer = { id: 'u-ada', name: 'Ada Lovelace', email: 'ada@plant.org' }
    const tasks = [
      task(1, { isBlocked: true, blockedBy: [ref(9)], assignee: 'Ada Lovelace', assigneeUserId: 'u-ada' }),
      task(2, { assignee: 'ADA@plant.org' }),
      task(3, { assignee: 'Ada Lovelace', assigneeUserId: 'u-other' }),
      task(4)
    ]
    const keys = (f: Partial<ReturnType<typeof emptyFilters>>) => tasks.filter(t => matchesFilters(t, { ...emptyFilters(), ...f }, Date.now(), viewer)).map(t => t.taskKey)
    expect(keys({ blocked: 'blocked' })).toEqual(['TASK-000001'])
    expect(keys({ blocked: 'unblocked' })).toEqual(['TASK-000002', 'TASK-000003', 'TASK-000004'])
    expect(keys({ mine: true })).toEqual(['TASK-000001', 'TASK-000002'])
    expect(isMine(tasks[0]!, null)).toBe(false)
    expect(isTaskBlocked(tasks[0]!)).toBe(true)
  })
})

const hrefOf = (to: any) => typeof to === 'string' ? to : `${to.path}`
const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (p, { slots }) => () => h('a', { href: hrefOf(p.to) }, slots.default?.()) })

describe('task page: blockers', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  let board: TaskBoardTask[]

  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    // useOrganizationNames (organisation names on the task page) keeps its cache in useState.
    vi.stubGlobal('useState', (_key: string, init?: () => unknown) => stateRef(init ? init() : undefined))
    vi.stubGlobal('useHead', vi.fn())
    board = [
      task(1, { status: 'InProgress', blocks: [ref(2)] }),
      task(2, { isBlocked: true, blockedBy: [ref(1, 'InProgress')] }),
      task(3),
      task(4, { organizationId: 'org-2' })
    ]
    fetchMock = vi.fn(async (url: string, options?: { method?: string; body?: any }) => {
      const method = options?.method ?? 'GET'
      if (url === '/api/v1/tasks' && method === 'GET') return board.map(t => ({ ...t }))
      if (url === '/api/users') return { success: true, users: [] }
      if (url === `/api/v1/tasks/${ID(2)}/blockers` && method === 'POST') return { ...board[1], blockedBy: [ref(1, 'InProgress'), ref(3)] }
      if (url === `/api/v1/tasks/${ID(2)}/blockers/${ID(1)}` && method === 'DELETE') return { ...board[1], isBlocked: false, blockedBy: [] }
      if (url === `/api/v1/tasks/${ID(2)}/comments`) return []
      if (/^\/api\/v1\/tasks\/[^/]+$/.test(url) && method === 'GET') return board.find(t => url.endsWith(t.id))
      if (url.endsWith('/move')) throw blocked409([ref(1, 'InProgress')])
      throw new Error(`unexpected ${method} ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
    toast.error.mockClear()
  })
  afterEach(() => vi.unstubAllGlobals())

  async function mountTaskPage(path: string) {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dashboard/tasks/:id', component: { render: () => null } }, { path: '/:p(.*)*', component: { render: () => null } }] })
    await router.push(path)
    await router.isReady()
    const page = (await import('~/pages/dashboard/tasks/[id].vue')).default
    const wrapper = mount(page, { global: { plugins: [router], stubs: { NuxtLink, Icon: true } } })
    await flushPromises()
    return wrapper
  }

  it('lists "Blocked by" and "Blocks" with links, and refuses Done before asking the server', { timeout: 30000 }, async () => {
    const wrapper = await mountTaskPage('/dashboard/tasks/TASK-000002')
    expect(wrapper.find('[data-testid="task-blocked"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="task-blocked-reason"]').text()).toContain('TASK-000001 (In progress)')
    expect(wrapper.find('[data-testid="task-blocked-by"]').text()).toContain('Task 1')
    expect(wrapper.findAll('a').map(a => a.attributes('href'))).toContain('/dashboard/tasks/TASK-000001')
    expect(wrapper.find('[data-testid="task-blocks"]').text()).toContain('No task waits for this one.')

    await wrapper.find('[data-testid="task-move"]').findAll('[role="radio"]').find(b => b.text() === 'Done')!.trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([url]) => String(url).endsWith('/move'))).toBe(false)
    expect(toast.error).toHaveBeenCalledWith('TASK-000002 cannot be done while its blocker TASK-000001 (In progress) is not done.')
  })

  it('removes a blocker and re-reads the former blocker', async () => {
    const wrapper = await mountTaskPage('/dashboard/tasks/TASK-000002')
    await wrapper.find('[data-testid="task-blocker-remove-TASK-000001"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tasks/${ID(2)}/blockers/${ID(1)}`, { method: 'DELETE' })
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tasks/${ID(1)}`)
    expect(wrapper.find('[data-testid="task-blocked"]').exists()).toBe(false)
  })

  it('a 409 TaskBlocked of a move names the open blockers', async () => {
    board[1] = task(2) // the page does not know the blocker yet
    const wrapper = await mountTaskPage('/dashboard/tasks/TASK-000002')
    await wrapper.find('[data-testid="task-move"]').findAll('[role="radio"]').find(b => b.text() === 'Done')!.trigger('click')
    await flushPromises()
    expect(toast.error).toHaveBeenCalledWith('TASK-000002 cannot be done while its blocker TASK-000001 (In progress) is not done.')
    expect(wrapper.find('[data-testid="task-status"]').text()).toBe('To do')
  })
})

describe('task board: blocked tasks', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    // useOrganizationNames (organisation names on the task page) keeps its cache in useState.
    vi.stubGlobal('useState', (_key: string, init?: () => unknown) => stateRef(init ? init() : undefined))
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => store.set(k, v) })
    fetchMock = vi.fn(async (url: string, options?: { method?: string; query?: any }) => {
      const method = options?.method ?? 'GET'
      if (url === '/api/v1/tasks' && method === 'GET') {
        return [task(1, { status: 'InProgress', blocks: [ref(2)] }), task(2, { isBlocked: true, blockedBy: [ref(1, 'InProgress')] }), task(3)]
      }
      if (url === '/api/users') return { success: true, users: [] }
      throw new Error(`unexpected ${method} ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
    toast.error.mockClear()
  })
  afterEach(() => vi.unstubAllGlobals())

  async function mountBoard(path = '/dashboard/tasks') {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] })
    await router.push(path)
    const page = (await import('~/pages/dashboard/tasks/index.vue')).default
    const wrapper = mount(page, { global: { plugins: [router], stubs: { NuxtLink } } })
    await flushPromises()
    return wrapper
  }

  it('badges blocked cards with the open blockers, filters them and refuses a move to Done', { timeout: 30000 }, async () => {
    const wrapper = await mountBoard()
    const badge = wrapper.find('[data-testid="task-card-TASK-000002"] [data-testid="task-blocked"]')
    expect(badge.attributes('title')).toBe('Blocked: waiting for TASK-000001 (In progress)')
    expect(wrapper.find('[data-testid="task-card-TASK-000001"] [data-testid="task-blocked"]').exists()).toBe(false)

    await wrapper.find('[data-testid="task-filter-blocked"]').findAll('[role="radio"]').find(c => c.text() === 'Blocked')!.trigger('click')
    expect(wrapper.findAll('[data-testid^="task-card-TASK"]').map(c => c.attributes('data-testid'))).toEqual(['task-card-TASK-000002'])

    await wrapper.find('[data-testid="task-card-TASK-000002"] select').setValue('Done')
    await flushPromises()
    expect(toast.error).toHaveBeenCalledWith('TASK-000002 cannot be done while its blocker TASK-000001 (In progress) is not done.')
    expect(fetchMock.mock.calls.some(([url]) => String(url).endsWith('/move'))).toBe(false)
    // The card's state select shows the task's real state again.
    expect((wrapper.find('[data-testid="task-card-TASK-000002"] select').element as HTMLSelectElement).value).toBe('ToDo')
  })
  it('clears the Blocked badge of the waiting task as soon as its blocker is done, without a refresh (r9 C2)', { timeout: 30000 }, async () => {
    fetchMock.mockImplementation(async (url: string, options?: { method?: string }) => {
      const method = options?.method ?? 'GET'
      if (url === '/api/v1/tasks' && method === 'GET') {
        return [task(1, { status: 'InProgress', blocks: [ref(2)] }), task(2, { isBlocked: true, blockedBy: [ref(1, 'InProgress')] }), task(3)]
      }
      if (url === '/api/users') return { success: true, users: [] }
      if (url === `/api/v1/tasks/${ID(1)}/move` && method === 'POST') return task(1, { status: 'Done', blocks: [ref(2)] })
      if (url === `/api/v1/tasks/${ID(2)}` && method === 'GET') return task(2, { isBlocked: false, blockedBy: [ref(1, 'Done')] })
      throw new Error(`unexpected ${method} ${url}`)
    })
    const wrapper = await mountBoard()
    expect(wrapper.find('[data-testid="task-card-TASK-000002"] [data-testid="task-blocked"]').exists()).toBe(true)
    await wrapper.find('[data-testid="task-card-TASK-000001"] select').setValue('Done')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([url, o]) => url === `/api/v1/tasks/${ID(2)}` && (o?.method ?? 'GET') === 'GET')).toBe(true)
    expect(wrapper.find('[data-testid="task-card-TASK-000002"] [data-testid="task-blocked"]').exists()).toBe(false)
  })
})

describe('shared tasks (no organisation) for an organisation user (review r8 C3)', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  const shared = () => task(5, { organizationId: null, blockedBy: [ref(6)], description: 'Plant-wide check' })
  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    // useOrganizationNames (organisation names on the task page) keeps its cache in useState.
    vi.stubGlobal('useState', (_key: string, init?: () => unknown) => stateRef(init ? init() : undefined))
    vi.stubGlobal('useHead', vi.fn())
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => store.set(k, v) })
    fetchMock = vi.fn(async (url: string, options?: { method?: string }) => {
      const method = options?.method ?? 'GET'
      if (url === '/api/v1/tasks' && method === 'GET') return [shared(), task(6, { organizationId: null, blocks: [ref(5)] }), task(3)]
      if (url === '/api/users') return { success: true, users: [] }
      if (url === `/api/v1/tasks/${ID(5)}/comments`) return []
      throw new Error(`unexpected ${method} ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
    toast.error.mockClear()
  })
  afterEach(() => vi.unstubAllGlobals())

  it('the task page shows why the task is read-only and offers no edit, move, delete or dependency action', { timeout: 30000 }, async () => {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dashboard/tasks/:id', component: { render: () => null } }, { path: '/:p(.*)*', component: { render: () => null } }] })
    await router.push('/dashboard/tasks/TASK-000005')
    await router.isReady()
    const page = (await import('~/pages/dashboard/tasks/[id].vue')).default
    const wrapper = mount(page, { global: { plugins: [router], stubs: { NuxtLink, Icon: true } } })
    await flushPromises()

    expect(wrapper.get('[data-testid="task-read-only"]').text()).toContain('Shared task (no organisation)')
    expect(wrapper.find('[data-testid="task-delete"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="task-description-edit"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="task-form"] fieldset').attributes('disabled')).toBeDefined()
    expect(wrapper.find('[data-testid="task-blockers-read-only"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="task-blocker-remove-TASK-000006"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="task-blocker-add"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="task-blocked-add"]').exists()).toBe(false)

    await wrapper.find('[data-testid="task-move"]').findAll('[role="radio"]').find(b => b.text() === 'Done')!.trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([, o]) => (o as { method?: string } | undefined)?.method && (o as { method?: string }).method !== 'GET')).toBe(false)
  })

  it('the board disables the state select and the side panel\'s edit actions of a shared task, not of the organisation\'s own', { timeout: 30000 }, async () => {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] })
    await router.push('/dashboard/tasks')
    const page = (await import('~/pages/dashboard/tasks/index.vue')).default
    const wrapper = mount(page, { global: { plugins: [router], stubs: { NuxtLink } } })
    await flushPromises()

    const sharedCard = wrapper.get('[data-testid="task-card-TASK-000005"]')
    expect(sharedCard.attributes('draggable')).toBe('false')
    expect(sharedCard.get('select').attributes('disabled')).toBeDefined()
    expect(sharedCard.get('select').attributes('title')).toContain('Shared task')
    expect(wrapper.get('[data-testid="task-card-TASK-000003"] select').attributes('disabled')).toBeUndefined()

    await sharedCard.trigger('click')
    await flushPromises()
    const panel = wrapper.get('[data-testid="task-detail"]')
    expect(panel.get('[data-testid="task-detail-read-only"]').text()).toContain('Shared task (no organisation)')
    expect(panel.findAll('button').some(b => b.text().includes('Delete') || b.text() === 'Save')).toBe(false)
    expect(panel.find('[data-testid="task-links-read-only"]').exists()).toBe(true)
    expect(panel.find('[data-testid="task-link-blocker-picker"]').exists()).toBe(false)
  })
})

describe('a done blocker stays listed (r9 C2)', () => {
  it('lists a blocker that is done under "Blocked by" with its state, without the Blocked badge reason', async () => {
    const { default: TaskBlockersPanel } = await import('~/components/tasks/TaskBlockersPanel.vue')
    const wrapper = mount(TaskBlockersPanel, {
      props: { task: task(2, { isBlocked: false, blockedBy: [ref(1, 'Done')] }), tasks: [task(1, { status: 'Done' }), task(2)] },
      global: { stubs: { NuxtLink } }
    })
    const blockedBy = wrapper.find('[data-testid="task-blocked-by"]').text()
    expect(blockedBy).toContain('Task 1')
    expect(blockedBy).toContain('Done')
    expect(blockedBy).not.toContain('Nothing blocks this task.')
  })
})
