import { describe, it, expect, vi, afterEach, beforeAll, beforeEach } from 'vitest'
import type { Component } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'
import {
  DEFAULT_VIEW_PREFS, TASK_BOARD_PREFS_KEY, UNASSIGNED,
  activeFilterCount, assigneesOf, emptyFilters, isOverdue, loadViewPrefs, matchesFilters, naturalDir, parseViewPrefs,
  priorityBadge, priorityRank, saveViewPrefs, severityBadge, severityRank, sortTasks
} from '~/utils/taskBoardView'
import type { TaskBoardTask } from '~/utils/taskTracking'

const TICKET = '11111111-2222-4333-8444-555555555555'

function task(key: string, overrides: Partial<TaskBoardTask> = {}): TaskBoardTask {
  return {
    id: `id-${key}`, taskKey: key, title: `Task ${key}`, description: null, status: 'ToDo', priority: 'Medium', severity: 'Moderate',
    assignee: null, dueAt: null, sortOrder: 1, organizationId: 'org-1', createdBy: 'tech', createdAt: '2026-11-14T08:00:00Z',
    updatedAt: '2026-11-14T08:00:00Z', completedAt: null, linkedTickets: [], assigneeUserId: null, blockedBy: [], blocks: [], isBlocked: false,
    mentions: [], unresolvedMentions: [], commentCount: 0, ...overrides
  }
}

const keys = (list: TaskBoardTask[]) => list.map(t => t.taskKey)

describe('task board sorting (mirrors TaskBoardSort)', () => {
  const a = task('TASK-000001', { priority: 'Low', severity: 'Minor', status: 'ToDo', dueAt: '2026-11-18T12:00:00Z', sortOrder: 1, createdAt: '2026-11-14T08:00:00Z' })
  const b = task('TASK-000002', { priority: 'Critical', severity: 'Moderate', status: 'Done', sortOrder: 1, createdAt: '2026-11-14T09:00:00Z' })
  const c = task('TASK-000003', { priority: 'High', severity: 'Critical', status: 'InProgress', dueAt: '2026-11-16T12:00:00Z', sortOrder: 1, createdAt: '2026-11-14T10:00:00Z' })
  const d = task('TASK-000004', { priority: 'High', severity: 'Major', status: 'ToDo', dueAt: '2026-11-17T12:00:00Z', sortOrder: 2, createdAt: '2026-11-14T11:00:00Z' })
  const all = [a, b, c, d]

  it('ranks the scales', () => {
    expect(['Low', 'Medium', 'High', 'Critical', 'x'].map(priorityRank)).toEqual([1, 2, 3, 4, 0])
    expect(['Minor', 'Moderate', 'Major', 'Critical'].map(severityRank)).toEqual([1, 2, 3, 4])
    expect(naturalDir('priority')).toBe('desc')
    expect(naturalDir('severity')).toBe('desc')
    expect(naturalDir('created')).toBe('desc')
    expect(naturalDir('status')).toBe('asc')
    expect(naturalDir('due')).toBe('asc')
  })

  it('sorts by priority, severity, state and due date with the backend tie-breaks', () => {
    expect(keys(sortTasks(all, 'priority'))).toEqual(['TASK-000002', 'TASK-000003', 'TASK-000004', 'TASK-000001'])
    // Ascending flips only the primary key: equal priorities stay most severe first.
    expect(keys(sortTasks(all, 'priority', 'asc'))).toEqual(['TASK-000001', 'TASK-000003', 'TASK-000004', 'TASK-000002'])
    expect(keys(sortTasks(all, 'severity'))).toEqual(['TASK-000003', 'TASK-000004', 'TASK-000002', 'TASK-000001'])
    expect(keys(sortTasks(all, 'status'))).toEqual(['TASK-000004', 'TASK-000001', 'TASK-000003', 'TASK-000002'])
    expect(keys(sortTasks(all, 'due'))).toEqual(['TASK-000003', 'TASK-000004', 'TASK-000001', 'TASK-000002'])
    expect(keys(sortTasks(all, 'due', 'desc'))).toEqual(['TASK-000001', 'TASK-000004', 'TASK-000003', 'TASK-000002'])
    expect(keys(sortTasks(all, 'manual'))).toEqual(['TASK-000001', 'TASK-000004', 'TASK-000003', 'TASK-000002'])
    expect(keys(sortTasks(all, 'created'))).toEqual(['TASK-000004', 'TASK-000003', 'TASK-000002', 'TASK-000001'])
    expect(keys(sortTasks(all, 'key', 'desc'))).toEqual(['TASK-000004', 'TASK-000003', 'TASK-000002', 'TASK-000001'])
  })

  it('is stable for equal keys and does not mutate the input', () => {
    const x = task('TASK-000010', { createdAt: '2026-11-14T08:00:00Z' })
    const y = task('TASK-000011', { createdAt: '2026-11-14T08:00:00Z' })
    const input = [y, x]
    expect(keys(sortTasks(input, 'priority'))).toEqual(['TASK-000010', 'TASK-000011'])
    expect(keys(input)).toEqual(['TASK-000011', 'TASK-000010'])
  })
})

describe('task board filters', () => {
  const now = new Date('2026-11-15T12:00:00Z').getTime()
  const linked = task('TASK-000001', {
    assignee: 'Ada', priority: 'High', severity: 'Major', dueAt: '2026-11-14T12:00:00Z',
    linkedTickets: [{ ticketId: TICKET, ticketNumber: 'TKT-000042', title: 'Gripper', status: 'Resolved', blocksClosure: true }]
  })
  const free = task('TASK-000002', { title: 'Clean filter', dueAt: '2026-11-14T12:00:00Z', status: 'Done' })

  it('filters by text (incl. ticket numbers), assignee, priority, severity, link and overdue', () => {
    const match = (f: Partial<ReturnType<typeof emptyFilters>>) => [linked, free].filter(t => matchesFilters(t, { ...emptyFilters(), ...f }, now)).map(t => t.taskKey)
    expect(match({})).toEqual(['TASK-000001', 'TASK-000002'])
    expect(match({ text: 'tkt-000042' })).toEqual(['TASK-000001'])
    expect(match({ text: 'filter' })).toEqual(['TASK-000002'])
    expect(match({ assignee: 'ada' })).toEqual(['TASK-000001'])
    expect(match({ assignee: UNASSIGNED })).toEqual(['TASK-000002'])
    expect(match({ priority: 'High' })).toEqual(['TASK-000001'])
    expect(match({ severity: 'Moderate' })).toEqual(['TASK-000002'])
    expect(match({ linked: 'linked' })).toEqual(['TASK-000001'])
    expect(match({ linked: 'unlinked' })).toEqual(['TASK-000002'])
    // A Done task is never overdue.
    expect(match({ overdueOnly: true })).toEqual(['TASK-000001'])
    expect(isOverdue(free, now)).toBe(false)
    expect(activeFilterCount({ ...emptyFilters(), text: ' x ', overdueOnly: true })).toBe(2)
    expect(assigneesOf([linked, free, task('TASK-000003', { assignee: 'ada' }), task('TASK-000004', { assignee: 'Bob' })])).toEqual(['Ada', 'Bob'])
  })
})

describe('priority and severity badges', () => {
  it('carry the level as text and an accessible title, not only a color', () => {
    expect(priorityBadge('Critical')).toMatchObject({ label: 'Critical', title: 'Priority: Critical' })
    expect(priorityBadge('Critical').className).toContain('rose')
    expect(priorityBadge(undefined).label).toBe('Medium')
    expect(severityBadge('Major').label).toBe('Major')
    expect(severityBadge('Major').title).toMatch(/^Severity: Major \(/)
    expect(severityBadge('Critical').className).not.toBe(severityBadge('Minor').className)
    expect(severityBadge('bogus').label).toBe('Moderate')
  })
})

describe('view preferences', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('parses the URL query with natural directions and fallbacks', () => {
    expect(parseViewPrefs({ view: 'list', sort: 'state' })).toEqual({ view: 'list', sort: 'status', dir: 'asc' })
    expect(parseViewPrefs({ sort: 'priority' })).toEqual({ view: 'board', sort: 'priority', dir: 'desc' })
    expect(parseViewPrefs({ sort: 'priority', dir: 'asc' }).dir).toBe('asc')
    expect(parseViewPrefs({ view: 'grid', sort: 'colour', dir: 'up' })).toEqual(DEFAULT_VIEW_PREFS)
  })

  it('round-trips through localStorage and survives blocked storage', () => {
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => store.set(k, v) })
    saveViewPrefs({ view: 'list', sort: 'severity', dir: 'asc' })
    expect(JSON.parse(store.get(TASK_BOARD_PREFS_KEY)!)).toEqual({ view: 'list', sort: 'severity', dir: 'asc' })
    expect(loadViewPrefs()).toEqual({ view: 'list', sort: 'severity', dir: 'asc' })

    vi.stubGlobal('localStorage', { getItem: () => { throw new Error('denied') }, setItem: () => { throw new Error('denied') } })
    expect(() => saveViewPrefs(DEFAULT_VIEW_PREFS)).not.toThrow()
    expect(loadViewPrefs()).toEqual(DEFAULT_VIEW_PREFS)
  })
})

describe('task board page: list view, sorting and quick edit', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  let TasksPage: Component

  // The first import of the page (icons, UI components) takes several seconds.
  beforeAll(async () => {
    vi.stubGlobal('definePageMeta', vi.fn())
    TasksPage = (await import('~/pages/dashboard/tasks/index.vue')).default
  }, 60_000)
  const rows = () => [
    task('TASK-000001', { id: 'a', priority: 'Low', status: 'Done' }),
    task('TASK-000002', { id: 'b', priority: 'Critical', status: 'ToDo', assignee: 'Ada' }),
    task('TASK-000003', { id: 'c', priority: 'High', status: 'InProgress', dueAt: '2020-01-01T12:00:00Z' })
  ]

  beforeEach(() => {
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => store.set(k, v) })
    fetchMock = vi.fn(async (url: string, options?: { method?: string; body?: any }) => {
      if (url === '/api/v1/tasks' && !options?.method) return rows()
      if (url === '/api/users') return { success: true, users: [] }
      if (url === '/api/v1/tasks/b' && options?.method === 'PUT') return { ...rows()[1], ...options.body }
      throw new Error(`unexpected ${options?.method ?? 'GET'} ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
    vi.stubGlobal('definePageMeta', vi.fn())
  })
  afterEach(() => vi.unstubAllGlobals())

  async function mountPage(path = '/dashboard/tasks') {
    const { createRouter, createMemoryHistory } = await import('vue-router')
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { template: '<div />' } }] })
    await router.push(path)
    const wrapper = mount(TasksPage, { global: { plugins: [router], stubs: { NuxtLink: { template: '<a><slot /></a>' } } } })
    await flushPromises()
    return { wrapper, router }
  }

  const rowKeys = (wrapper: Awaited<ReturnType<typeof mountPage>>['wrapper']) =>
    wrapper.findAll('[data-testid^="task-row-TASK"]').map(r => r.attributes('data-testid')!.replace('task-row-', ''))

  it('opens the list view from the URL and sorts all tasks by state', async () => {
    const { wrapper } = await mountPage('/dashboard/tasks?view=list&sort=state')
    expect(rowKeys(wrapper)).toEqual(['TASK-000002', 'TASK-000003', 'TASK-000001'])
    expect(wrapper.find('[data-testid="task-row-TASK-000003"]').text()).toContain('Overdue')

    await wrapper.find('[data-testid="task-list-sort-status"]').trigger('click')
    await flushPromises()
    expect(rowKeys(wrapper)).toEqual(['TASK-000001', 'TASK-000003', 'TASK-000002'])
    expect(JSON.parse(localStorage.getItem('heimdall.taskBoard.view')!)).toEqual({ view: 'list', sort: 'status', dir: 'desc' })
  })

  it('orders cards within each kanban column by the chosen sort and shows the badges', async () => {
    const { wrapper, router } = await mountPage()
    await wrapper.find('[data-testid="task-sort"]').setValue('priority')
    await flushPromises()
    expect(router.currentRoute.value.query.sort).toBe('priority')
    const card = wrapper.find('[data-testid="task-card-TASK-000002"]')
    expect(card.find('[data-testid="task-priority"]').text()).toContain('Critical')
    expect(card.find('[data-testid="task-priority"]').attributes('title')).toBe('Priority: Critical')
    expect(card.find('[data-testid="task-severity"]').text()).toContain('Moderate')
    expect(wrapper.find('[data-testid="task-column-count-InProgress"]').text()).toContain('1 overdue')
  })

  it('filters by priority and quick-edits priority in the list', async () => {
    const { wrapper } = await mountPage('/dashboard/tasks?view=list')
    const criticalChip = wrapper.find('[data-testid="task-filter-priority"]').findAll('[role="radio"]').find(c => c.text() === 'Critical')!
    await criticalChip.trigger('click')
    expect(rowKeys(wrapper)).toEqual(['TASK-000002'])
    expect(wrapper.find('[data-testid="task-board-summary"]').text()).toContain('1 of 3 tasks')

    await wrapper.find('[data-testid="task-row-TASK-000002"] [data-testid="task-row-priority"]').setValue('High')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/tasks/b', { method: 'PUT', body: { priority: 'High' } })
    // The edited task no longer matches the Critical filter.
    expect(rowKeys(wrapper)).toEqual([])
    await wrapper.find('[data-testid="task-filter-clear"]').trigger('click')
    expect(rowKeys(wrapper)).toHaveLength(3)
  })
})

describe('TicketLinkedTasksPanel: create a board task', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('inherits the ticket priority by default and sends a picked severity', async () => {
    const fetchMock = vi.fn(async (url: string, options?: { method?: string; body?: any }) => {
      if (url === '/api/v1/integrations/task-trackers') return []
      if (url.endsWith('/task-links') && !options?.method) return { ticketId: TICKET, ticketStatus: 'Open', canClose: true, closureBlockedReason: null, links: [] }
      if (url.endsWith('/task-links/create')) {
        return { id: 'n', ticketId: TICKET, provider: 'heimdall', connectionId: null, connectionName: null, externalKey: 'TASK-000009', externalId: 'x', url: null,
          title: 'T', status: 'To do', statusCategory: 'ToDo', assignee: null, blocksClosure: true, lastSyncedAt: null, lastSyncError: null, createdBy: null, createdAt: '2026-11-15T00:00:00Z' }
      }
      throw new Error(`unexpected ${options?.method ?? 'GET'} ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
    const { default: Panel } = await import('~/components/tickets/TicketLinkedTasksPanel.vue')
    const wrapper = mount(Panel, { props: { ticketId: TICKET, ticketStatus: 'Open', ticketPriority: 'high' } })
    await flushPromises()
    await wrapper.find('[data-testid="linked-tasks-create"]').trigger('click')
    expect(wrapper.find('[data-testid="linked-tasks-priority"] [role="radio"]').text()).toBe('High (ticket)')
    await wrapper.find('[data-testid="linked-tasks-severity"]').findAll('[role="radio"]').find(r => r.text() === 'Major')!.trigger('click')
    await wrapper.find('[data-testid="linked-tasks-submit"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tickets/${TICKET}/task-links/create`, {
      method: 'POST', body: { title: undefined, connectionId: null, provider: 'heimdall', blocksClosure: true, severity: 'Major' }
    })
  }, 30_000)
})
