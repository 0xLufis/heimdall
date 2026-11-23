import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref as vueRef } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import { FREE_TEXT_PREFIX, assigneeChange, assigneeLabel, assigneeOptions, assigneeValue, initialsOf, type DirectoryUser } from '~/utils/taskAssignee'
import { resetTaskAssignees } from '~/composables/useTaskAssignees'
import type { TaskBoardTask } from '~/utils/taskTracking'

/** Task board people (assignee as a person, "My tasks", avatars) and comments with mentions. */
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), toast) }))
vi.mock('~/services/maintenance', () => ({ getMaintenanceService: () => ({ subscribeToEvents: () => () => {} }) }))
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  return { ...actual, useAuthSession: () => ({ user: vueRef({ id: 'u-ada', name: 'Ada Lovelace', email: 'ada@plant.org' }), activeOrg: vueRef({ id: 'org-1' }), userRole: vueRef('technician') }) }
})

const ID = (n: number) => `7b0f3b0e-0000-4000-8000-${String(n).padStart(12, '0')}`
function task(n: number, overrides: Partial<TaskBoardTask> = {}): TaskBoardTask {
  return {
    id: ID(n), taskKey: `TASK-00000${n}`, title: `Task ${n}`, description: null, status: 'ToDo', priority: 'Medium', severity: 'Moderate',
    assignee: null, dueAt: null, sortOrder: n, organizationId: 'org-1', createdBy: 'tech', createdAt: '2026-11-14T08:00:00Z',
    updatedAt: '2026-11-14T08:00:00Z', completedAt: null, linkedTickets: [], assigneeUserId: null, blockedBy: [], blocks: [], isBlocked: false,
    mentions: [], unresolvedMentions: [], commentCount: 0, ...overrides
  }
}
const users: DirectoryUser[] = [
  { id: 'u-ada', name: 'Ada Lovelace', email: 'ada@plant.org', organizations: [{ id: 'org-1' }] },
  { id: 'u-ben', name: 'Ben Builder', email: 'ben@plant.org', organizations: [{ id: 'org-1' }] },
  { id: 'u-cid', name: 'Cid Other', email: 'cid@else.org', organizations: [{ id: 'org-2' }] },
  { id: 'u-dan', name: 'Dan Banned', email: 'dan@plant.org', banned: true, organizations: [{ id: 'org-1' }] }
]

describe('assignee picker values', () => {
  const free = task(1, { assignee: 'Night shift' })
  const person = task(2, { assignee: 'Ada Lovelace', assigneeUserId: 'u-ada' })
  const ids = new Set(users.map(u => u.id))

  it('encodes the stored assignee', () => {
    expect(assigneeValue(task(3))).toBe('')
    expect(assigneeValue(free)).toBe(`${FREE_TEXT_PREFIX}Night shift`)
    expect(assigneeValue(person)).toBe('u-ada')
  })

  it('offers the organisation\'s active members, keeping a free-text or departed assignee', () => {
    expect(assigneeOptions(users, 'org-1').map(o => o.id)).toEqual(['u-ada', 'u-ben'])
    expect(assigneeOptions(users, null).map(o => o.id)).toEqual(['u-ada', 'u-ben', 'u-cid'])
    expect(assigneeOptions(users, 'org-1', free)[0]).toMatchObject({ id: 'text:Night shift', label: 'Night shift' })
    expect(assigneeOptions(users, 'org-1', task(4, { assignee: 'Eve Gone', assigneeUserId: 'u-eve' }))[0]).toMatchObject({ id: 'u-eve', label: 'Eve Gone' })
  })

  it('turns a pick into the write: person, kept or typed free text, unassign, or nothing', () => {
    expect(assigneeChange('u-ben', free, ids)).toEqual({ assigneeUserId: 'u-ben' })
    expect(assigneeChange('text:Night shift', free, ids)).toBeNull()
    expect(assigneeChange('u-ada', person, ids)).toBeNull()
    expect(assigneeChange('Contractor Ltd', person, ids)).toEqual({ assignee: 'Contractor Ltd' })
    expect(assigneeChange('', person, ids)).toEqual({ assignee: '' })
    expect(assigneeChange('', task(3), ids)).toBeNull()
    expect(assigneeChange('ben@plant.org', null, ids)).toEqual({ assignee: 'ben@plant.org' })
    expect(assigneeChange('Night shift', free, ids)).toBeNull()
  })

  it('labels values and draws initials', () => {
    expect(assigneeLabel('u-ben', users)).toBe('Ben Builder')
    expect(assigneeLabel('text:Night shift', users)).toBe('Night shift')
    expect(initialsOf('Ada Lovelace')).toBe('AL')
    expect(initialsOf('ada@plant.org')).toBe('AO')
    expect(initialsOf('Bob')).toBe('BO')
    expect(initialsOf('')).toBe('?')
  })
})

const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (p, { slots }) => () => h('a', { href: typeof p.to === 'string' ? p.to : p.to?.path }, slots.default?.()) })

describe('assignee as a person on the board and the task page', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  let board: TaskBoardTask[]
  beforeEach(() => {
    resetTaskAssignees()
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('useHead', vi.fn())
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => store.set(k, v) })
    board = [
      task(1, { assignee: 'Ada Lovelace', assigneeUserId: 'u-ada' }),
      task(2, { assignee: 'ada@plant.org' }),
      task(3, { assignee: 'Night shift' }),
      task(4)
    ]
    fetchMock = vi.fn(async (url: string, options?: { method?: string; body?: any }) => {
      const method = options?.method ?? 'GET'
      if (url === '/api/tasks' && method === 'GET') return board.map(t => ({ ...t }))
      if (url === '/api/users') return { success: true, users }
      if (/^\/api\/tasks\/[^/]+$/.test(url) && method === 'PUT') {
        const t = board.find(x => url.endsWith(x.id))!
        return options!.body.assigneeUserId ? { ...t, assigneeUserId: options!.body.assigneeUserId, assignee: users.find(u => u.id === options!.body.assigneeUserId)!.name } : { ...t, ...options!.body }
      }
      if (/\/comments$/.test(url)) return []
      throw new Error(`unexpected ${method} ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => vi.unstubAllGlobals())

  async function mountAt(path: string, page: () => Promise<any>) {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dashboard/tasks/:id', component: { render: () => null } }, { path: '/:p(.*)*', component: { render: () => null } }] })
    await router.push(path)
    await router.isReady()
    const wrapper = mount((await page()).default, { global: { plugins: [router], stubs: { NuxtLink, Icon: true } } })
    await flushPromises()
    return wrapper
  }
  const boardPage = () => import('~/pages/dashboard/tasks/index.vue')
  const taskPage = () => import('~/pages/dashboard/tasks/[id].vue')

  it('board: avatar for a person, "My tasks" keeps mine (by id or my name / e-mail as text)', { timeout: 30000 }, async () => {
    const wrapper = await mountAt('/dashboard/tasks', boardPage)
    expect(wrapper.find('[data-testid="task-card-TASK-000001"] [data-testid="task-assignee"] [role="img"]').attributes('aria-label')).toBe('Ada Lovelace')
    expect(wrapper.find('[data-testid="task-card-TASK-000003"] [data-testid="task-assignee"] [role="img"]').exists()).toBe(false)
    await wrapper.find('[data-testid="task-filter-mine"]').trigger('click')
    expect(wrapper.findAll('[data-testid^="task-card-TASK"]').map(c => c.attributes('data-testid'))).toEqual(['task-card-TASK-000001', 'task-card-TASK-000002'])
  })

  it('board list: picking a person sends assigneeUserId', async () => {
    const wrapper = await mountAt('/dashboard/tasks?view=list', boardPage)
    const select = wrapper.findAllComponents({ name: 'TaskAssigneeSelect' }).find(c => (c.props('current') as TaskBoardTask | null)?.id === ID(3))!
    select.vm.$emit('update:modelValue', 'u-ben')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/tasks/${ID(3)}`, { method: 'PUT', body: { assigneeUserId: 'u-ben' } })
  })

  it('task page: keeps a free-text assignee unless changed, assigns a person', async () => {
    const wrapper = await mountAt('/dashboard/tasks/TASK-000003', taskPage)
    expect(wrapper.find('[data-testid="task-save"]').attributes('disabled')).toBeDefined()
    wrapper.findComponent({ name: 'TaskAssigneeSelect' }).vm.$emit('update:modelValue', 'u-ben')
    await flushPromises()
    await wrapper.find('[data-testid="task-form"]').trigger('submit')
    await flushPromises()
    const put = fetchMock.mock.calls.find(([, o]) => o?.method === 'PUT')!
    expect(put[1].body).toMatchObject({ assigneeUserId: 'u-ben' })
    expect(put[1].body).not.toHaveProperty('assignee')
    expect(wrapper.find('[data-testid="task-assignee"]').text()).toContain('Ben Builder')
  })
})
