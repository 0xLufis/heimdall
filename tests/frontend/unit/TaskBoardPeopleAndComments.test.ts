import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref as vueRef, ref as stateRef } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import { FREE_TEXT_PREFIX, assigneeChange, assigneeLabel, assigneeOptions, assigneeValue, initialsOf, type DirectoryUser } from '~/utils/taskAssignee'
import { resetTaskAssignees } from '~/composables/useTaskAssignees'
import type { TaskBoardTask } from '~/utils/taskTracking'

/** Task board people (assignee as a person, "My tasks", avatars) and comments with mentions. */
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), toast) }))
vi.mock('~/components/common/ConfirmActionDialog.vue', () => ({
  default: defineComponent({
    name: 'ConfirmActionDialog',
    props: ['open', 'title', 'description', 'confirmLabel'],
    emits: ['update:open', 'confirm'],
    setup: (p, { emit }) => () => p.open ? h('div', { 'data-confirm': p.title }, [h('button', { 'data-confirm-yes': '', onClick: () => emit('confirm') }, 'yes')]) : null
  })
}))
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
    // A parenthesised suffix is no initial (r9 B6: "A(").
    expect(initialsOf('Ada Ampere (Demo)')).toBe('AA')
    expect(initialsOf('Otto (Demo)')).toBe('OT')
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
    // useOrganizationNames (organisation names on the task page) keeps its cache in useState.
    vi.stubGlobal('useState', (_key: string, init?: () => unknown) => stateRef(init ? init() : undefined))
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
      if (url === '/api/v1/tasks' && method === 'GET') return board.map(t => ({ ...t }))
      if (url === '/api/users') return { success: true, users }
      if (/^\/api\/v1\/tasks\/[^/]+$/.test(url) && method === 'PUT') {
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
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tasks/${ID(3)}`, { method: 'PUT', body: { assigneeUserId: 'u-ben' } })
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

describe('task comments', () => {
  const M1 = '0f1e2d3c-4b5a-4987-8654-3210fedcba98'
  let fetchMock: ReturnType<typeof vi.fn>
  let comments: any[]
  const comment = (id: string, overrides: Record<string, unknown> = {}) => ({
    id, taskId: ID(1), authorUserId: 'u-ada', authorName: 'Ada Lovelace', body: `Body ${id}`, createdAt: '2026-11-20T08:00:00Z', editedAt: null,
    mentions: [], unresolvedMentions: [], canEdit: true, ...overrides
  })
  beforeEach(() => {
    resetTaskAssignees()
    vi.stubGlobal('definePageMeta', vi.fn())
    // useOrganizationNames (organisation names on the task page) keeps its cache in useState.
    vi.stubGlobal('useState', (_key: string, init?: () => unknown) => stateRef(init ? init() : undefined))
    vi.stubGlobal('useHead', vi.fn())
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => store.set(k, v) })
    comments = [
      comment('c1', { body: `Bearing for @[Line 1 press](machine:${M1})`, mentions: [{ kind: 'machine', id: M1, label: 'Line 1 press', url: null }] }),
      comment('c2', { authorUserId: 'u-ben', authorName: 'Ben Builder', canEdit: false, editedAt: '2026-11-21T08:00:00Z' })
    ]
    fetchMock = vi.fn(async (url: string, options?: { method?: string; body?: any }) => {
      const method = options?.method ?? 'GET'
      if (url === '/api/v1/tasks' && method === 'GET') return [task(1, { commentCount: 2 }), task(2)]
      if (url === '/api/users') return { success: true, users }
      if (url === `/api/v1/tasks/${ID(1)}/comments` && method === 'GET') return comments.map(c => ({ ...c }))
      if (url === `/api/v1/tasks/${ID(1)}/comments` && method === 'POST') return comment('c3', { body: options!.body.body })
      if (url === `/api/v1/tasks/${ID(1)}/comments/c1` && method === 'PUT') return { ...comments[0], body: options!.body.body, editedAt: '2026-11-22T08:00:00Z' }
      if (url === `/api/v1/tasks/${ID(1)}/comments/c1` && method === 'DELETE') return null
      throw new Error(`unexpected ${method} ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => vi.unstubAllGlobals())

  async function mountTask() {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dashboard/tasks/:id', component: { render: () => null } }, { path: '/:p(.*)*', component: { render: () => null } }] })
    await router.push('/dashboard/tasks/TASK-000001')
    await router.isReady()
    const wrapper = mount((await import('~/pages/dashboard/tasks/[id].vue')).default, { global: { plugins: [router], stubs: { NuxtLink, Icon: true } } })
    await flushPromises()
    return wrapper
  }

  it('lists the thread with mentions as links; edit / delete only where the server allows', { timeout: 30000 }, async () => {
    const wrapper = await mountTask()
    const thread = wrapper.find('[data-testid="task-comments"]')
    expect(thread.text()).toContain('Ada Lovelace')
    expect(thread.find(`[data-mention="machine:${M1}"]`).attributes('href')).toBe(`/dashboard/machines/${M1}`)
    expect(wrapper.find('[data-testid="task-comment-edit-c1"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="task-comment-edit-c2"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="task-comment-c2"] [data-testid="task-comment-edited"]').exists()).toBe(true)
  })

  it('adds, edits and deletes a comment', async () => {
    const wrapper = await mountTask()
    await wrapper.find('[data-testid="task-comment-input"]').setValue('  Ordered @[Ben Builder](user:u-ben)  ')
    await wrapper.find('[data-testid="task-comment-form"]').trigger('submit')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tasks/${ID(1)}/comments`, { method: 'POST', body: { body: 'Ordered @[Ben Builder](user:u-ben)' } })
    expect(wrapper.find('[data-testid="task-comment-c3"]').exists()).toBe(true)
    expect((wrapper.find('[data-testid="task-comment-input"]').element as HTMLTextAreaElement).value).toBe('')

    await wrapper.find('[data-testid="task-comment-edit-c1"]').trigger('click')
    await wrapper.find('[data-testid="task-comment-input-c1"]').setValue('Bearing arrived')
    await wrapper.find('[data-testid="task-comment-save-c1"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tasks/${ID(1)}/comments/c1`, { method: 'PUT', body: { body: 'Bearing arrived' } })
    expect(wrapper.find('[data-testid="task-comment-c1"]').text()).toContain('Bearing arrived')

    await wrapper.find('[data-testid="task-comment-delete-c1"]').trigger('click')
    await wrapper.find('[data-confirm-yes]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tasks/${ID(1)}/comments/c1`, { method: 'DELETE' })
    expect(wrapper.find('[data-testid="task-comment-c1"]').exists()).toBe(false)
  })

  it('board cards show the comment count', async () => {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] })
    await router.push('/dashboard/tasks')
    const wrapper = mount((await import('~/pages/dashboard/tasks/index.vue')).default, { global: { plugins: [router], stubs: { NuxtLink } } })
    await flushPromises()
    expect(wrapper.find('[data-testid="task-card-TASK-000001"] [data-testid="task-comment-count"]').text()).toContain('2')
    expect(wrapper.find('[data-testid="task-card-TASK-000002"] [data-testid="task-comment-count"]').exists()).toBe(false)
  })
})
