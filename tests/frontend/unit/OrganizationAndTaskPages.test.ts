import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref as stateRef } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'

/**
 * The organisation page (/dashboard/organizations/<id | slug>), the task page
 * (/dashboard/tasks/<id | key>) and the Lua script page (/dashboard/scripts/<id>): render with data,
 * not found, their lists and cross-links point at them, and the writes they make.
 */
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))
vi.mock('~/components/common/ConfirmActionDialog.vue', () => ({
  default: defineComponent({
    name: 'ConfirmActionDialog',
    props: ['open', 'title', 'description', 'confirmLabel'],
    emits: ['update:open', 'confirm'],
    setup: (p, { emit }) => () => p.open ? h('div', { 'data-confirm': p.title }, [h('button', { 'data-confirm-yes': '', onClick: () => emit('confirm') }, 'yes')]) : null
  })
}))
vi.mock('~/components/lua/LuaRunHistory.vue', () => ({
  default: defineComponent({ name: 'LuaRunHistory', props: ['scriptId'], setup: (p, { expose }) => { expose({ reload: () => {} }); return () => h('div', { 'data-run-history': p.scriptId }) } })
}))
const sessionRole = vi.hoisted(() => ({ value: 'system_admin' }))
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  const { ref: vueRef } = await import('vue')
  const { isOrganizationAdminRole } = await import('~~/shared/roles')
  return {
    ...actual,
    useAuthSession: () => ({
      userRole: vueRef(sessionRole.value),
      user: vueRef({ id: 'u', name: 'Admin' }),
      isHeimdallAdmin: vueRef(isOrganizationAdminRole(sessionRole.value))
    })
  }
})
vi.mock('~/services/maintenance', () => ({ getMaintenanceService: () => ({ subscribeToEvents: () => () => {} }) }))
vi.mock('~/components/common/RbacButton.vue', () => ({
  default: defineComponent({
    name: 'RbacButton',
    props: ['hasPermission', 'tooltip'],
    inheritAttrs: false,
    setup: (p, { slots, attrs }) => () => h('button', { ...attrs, type: 'button', disabled: !p.hasPermission }, slots.default?.())
  })
}))

const hrefOf = (to: any) => typeof to === 'string' ? to : `${to.path}${to.query ? `?${new URLSearchParams(to.query).toString()}` : ''}`
const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (p, { slots }) => () => h('a', { href: hrefOf(p.to) }, slots.default?.()) })
const stubs = { NuxtLink, Icon: true }

const orgs = [
  { id: 'org-line-01', name: 'Line 01', slug: 'line-01', memberCount: 2, createdAt: '2026-01-05T00:00:00Z', ouPath: 'OU=Line01,DC=factory', vlanId: 101, vlanName: 'VLAN_101', canManage: true, canDelete: true },
  { id: 'org-line-02', name: 'Line 02', slug: 'line-02', memberCount: 12, canManage: false, canDelete: false }
]
const members = [
  { id: 'mem-1', role: 'owner', createdAt: '2026-01-06T00:00:00Z', user: { id: 'usr-anna', name: 'Anna Owner', email: 'anna@plant.org' } },
  { id: 'mem-2', role: 'member', createdAt: '2026-02-01T00:00:00Z', user: { id: 'usr-ben', name: 'Ben Member', email: 'ben@plant.org' } }
]
const tasks = [
  {
    id: '7b0f3b0e-0000-4000-8000-000000000001', taskKey: 'TASK-000001', title: 'Replace gripper pads', description: 'Both sides', status: 'ToDo', priority: 'High', severity: 'Major',
    assignee: 'Anna Tech', dueAt: '2020-01-01T12:00:00Z', sortOrder: 1, organizationId: 'org-line-01', createdBy: 'anna', createdAt: '2026-11-10T08:00:00Z', updatedAt: '2026-11-11T08:00:00Z', completedAt: null,
    linkedTickets: [{ ticketId: 't-42', ticketNumber: 'TKT-000042', title: 'Gripper fault', status: 'Open', blocksClosure: true }],
    assigneeUserId: null, blockedBy: [], blocks: [], isBlocked: false, mentions: [], unresolvedMentions: [], commentCount: 0, 
  },
  { id: '7b0f3b0e-0000-4000-8000-000000000002', taskKey: 'TASK-000002', title: 'Order spare belt', description: null, status: 'Done', priority: 'Low', severity: 'Minor', assignee: null, dueAt: null, sortOrder: 2, organizationId: null, createdBy: null, createdAt: '2026-11-10T08:00:00Z', updatedAt: '2026-11-11T08:00:00Z', completedAt: '2026-11-12T08:00:00Z', linkedTickets: [], assigneeUserId: null, blockedBy: [], blocks: [], isBlocked: false, mentions: [], unresolvedMentions: [], commentCount: 0 }
]

const scripts = [
  {
    id: 'scr-1', name: 'Nightly torque audit', description: 'Checks torque drift', triggerType: 'Scheduled', code: 'local x = 1\nreturn x', isActive: true,
    createdBy: 'anna', createdAt: '2026-11-01T08:00:00Z', updatedAt: '2026-11-10T08:00:00Z', lastExecutedAt: '2026-11-15T02:00:00Z', lastExecutionSuccess: false, lastExecutionError: 'attempt to index a nil value', organizationId: 'org-line-01'
  },
  { id: 'scr-2', name: 'Ticket enrichment', description: '', triggerType: 'SlaPreventiveCheck', code: 'return true', isActive: false, createdAt: '2026-11-01T08:00:00Z', updatedAt: '2026-11-10T08:00:00Z', organizationId: null }
]
const schedule = {
  scriptId: 'scr-1', scriptName: 'Nightly torque audit', scriptScheduled: true, scriptActive: true, configured: true, enabled: true, kind: 'Interval', intervalSeconds: 3600,
  timeZone: 'Europe/Budapest', timeoutSeconds: 30, maxTimeoutSeconds: 300, targetStationIds: ['m-1', 'm-2'], targetMachineGroupIds: [], nextRunAt: '2026-11-16T03:00:00Z', lastRunAt: '2026-11-15T02:00:00Z', lastRunStatus: 'Failed', running: false
}

let fetchMock: ReturnType<typeof vi.fn>
let membersAnswer: () => Promise<any>

const mountPage = async (load: () => Promise<any>, start: string) => {
  const router = createRouter({ history: createMemoryHistory(), routes: [
    { path: '/dashboard/organizations/:id', component: { render: () => null } },
    { path: '/dashboard/tasks/:id', component: { render: () => null } },
    { path: '/dashboard/scripts/:id', component: { render: () => null } },
    { path: '/:pathMatch(.*)*', component: { render: () => null } }
  ] })
  await router.push(start)
  await router.isReady()
  const wrapper = mount((await load()).default, { global: { plugins: [router], stubs } })
  await flushPromises()
  return { wrapper, router, hrefs: () => wrapper.findAll('a').map(a => a.attributes('href')) }
}
const orgPage = (start: string) => mountPage(() => import('~/pages/dashboard/organizations/[id].vue'), start)
const orgList = () => mountPage(() => import('~/pages/dashboard/organizations/index.vue'), '/dashboard/organizations')
const scriptPage = (start: string) => mountPage(() => import('~/pages/dashboard/scripts/[id].vue'), start)
const taskPage = (start: string) => mountPage(() => import('~/pages/dashboard/tasks/[id].vue'), start)

beforeEach(() => {
  sessionRole.value = 'system_admin'
  vi.stubGlobal('definePageMeta', vi.fn())
  // useOrganizationNames (organisation names on the task page) keeps its cache in useState.
  vi.stubGlobal('useState', (_key: string, init?: () => unknown) => stateRef(init ? init() : undefined))
  vi.stubGlobal('useHead', vi.fn())
  membersAnswer = () => Promise.resolve({ success: true, members: members.map(m => ({ ...m })) })
  fetchMock = vi.fn((url: string, options?: any) => {
    const method = options?.method ?? 'GET'
    if (url === '/api/organizations' && method === 'GET') return Promise.resolve({ success: true, canCreate: true, organizations: orgs })
    if (/^\/api\/organizations\/[^/]+\/members$/.test(url) && method === 'GET') return membersAnswer()
    if (url === '/api/v1/lua/scripts') return Promise.resolve(scripts)
    if (/\/scripts\/scr-1\/schedule$/.test(url)) return Promise.resolve(schedule)
    if (/\/schedule$/.test(url)) return Promise.resolve({ scriptId: 'scr-2', configured: false, scriptScheduled: false, scriptActive: false, enabled: false, targetStationIds: [], targetMachineGroupIds: [] })
    if (/\/schedule\/run-now$/.test(url)) return Promise.resolve({ id: 'run-1', scriptId: 'scr-1', status: 'Succeeded' })
    if (url === '/api/v1/tasks' && method === 'GET') return Promise.resolve(tasks.map(t => ({ ...t })))
    if (/^\/api\/v1\/tasks\/[^/]+$/.test(url) && method === 'PUT') return Promise.resolve({ ...tasks[0], ...options.body, dueAt: null })
    if (/^\/api\/v1\/tasks\/[^/]+\/move$/.test(url)) return Promise.resolve({ ...tasks[0], status: options.body.status })
    return Promise.resolve({ success: true })
  })
  vi.stubGlobal('$fetch', fetchMock)
})

describe('organisation page /dashboard/organizations/<id>', () => {
  it('renders the organisation with its facts and the member roster linking to the users', { timeout: 30000 }, async () => {
    const { wrapper, hrefs } = await orgPage('/dashboard/organizations/org-line-01')
    expect(wrapper.find('[data-testid="organization-title"]').text()).toBe('Line 01')
    const facts = wrapper.find('[data-testid="organization-facts"]').text()
    for (const fact of ['line-01', '2026-01-05', 'OU=Line01,DC=factory', '101 · VLAN_101']) expect(facts).toContain(fact)
    const roster = wrapper.find('[data-testid="organization-members"]')
    expect(roster.findAll('tr[data-row-key]')).toHaveLength(2)
    expect(roster.text()).toContain('anna@plant.org')
    expect(hrefs()).toEqual(expect.arrayContaining(['/dashboard/users/usr-anna', '/dashboard/users/usr-ben', '/dashboard/organizations']))
    expect(fetchMock.mock.calls.some(([url]) => url === '/api/organizations/org-line-01/members')).toBe(true)
  })

  it('resolves the slug as well as the id', async () => {
    const { wrapper } = await orgPage('/dashboard/organizations/line-02')
    expect(wrapper.find('[data-testid="organization-title"]').text()).toBe('Line 02')
  })

  it('a manager changes a role, removes a member after confirming, and adds one by e-mail', async () => {
    const { wrapper } = await orgPage('/dashboard/organizations/org-line-01')
    const benRow = wrapper.find('tr[data-row-key="mem-2"]')
    await benRow.findAll('[role="radio"]').find(b => b.text() === 'Admin')!.trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/organizations/org-line-01/members/mem-2', { method: 'PATCH', body: { role: 'admin' } })

    await benRow.find('button[aria-label="Remove Ben Member"]').trigger('click')
    expect(wrapper.find('[data-confirm="Remove member"]').exists()).toBe(true)
    await wrapper.find('[data-confirm-yes]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/organizations/org-line-01/members/mem-2', { method: 'DELETE' })
    expect(wrapper.find('tr[data-row-key="mem-2"]').exists()).toBe(false)

    const invite = wrapper.find('[data-testid="organization-invite"]')
    await invite.find('input[type="email"]').setValue('new@plant.org')
    await invite.trigger('submit')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/organizations/org-line-01/members', { method: 'POST', body: { email: 'new@plant.org', role: 'member' } })
  })

  it('an organisation manager invites every address and never adds an account directly (security review r10 E3)', async () => {
    sessionRole.value = 'group_leader'
    const { wrapper } = await orgPage('/dashboard/organizations/org-line-01')
    const invite = wrapper.find('[data-testid="organization-invite"]')
    expect(invite.text()).toContain('Invite')
    await invite.find('input[type="email"]').setValue('engineer@other-tenant.org')
    await invite.trigger('submit')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([url, options]) => url === '/api/organizations/org-line-01/members' && options?.method === 'POST')).toBe(false)
    expect(fetchMock).toHaveBeenCalledWith('/api/organizations/org-line-01/invitations', { method: 'POST', body: { email: 'engineer@other-tenant.org', role: 'member', userRole: 'user' } })
  })

  it('without the right to manage: roles are read-only, no invite form, rename and delete disabled', async () => {
    const { wrapper } = await orgPage('/dashboard/organizations/org-line-02')
    expect(wrapper.find('[data-testid="organization-members"] [role="radio"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="organization-invite"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="organization-rename"]').attributes('disabled')).toBeDefined()
    expect(wrapper.find('[data-testid="organization-delete"]').attributes('disabled')).toBeDefined()
  })

  it('says why the roster is hidden from a non-member instead of showing an empty list', async () => {
    membersAnswer = () => Promise.reject(Object.assign(new Error('Forbidden'), { statusCode: 403 }))
    const { wrapper } = await orgPage('/dashboard/organizations/org-line-02')
    expect(wrapper.find('[data-testid="organization-members-error"]').text()).toContain('Only members')
  })

  it('an unknown organisation is a not-found page linking back to the list', async () => {
    const { wrapper } = await orgPage('/dashboard/organizations/nope')
    expect(wrapper.find('[data-page-state="not-found"]').text()).toContain('nope')
    expect(wrapper.find('[data-testid="page-state-back"]').attributes('href')).toBe('/dashboard/organizations')
  })

  it('the list is a table whose rows link to the organisation pages', async () => {
    const { wrapper, hrefs } = await orgList()
    const table = wrapper.find('[data-testid="organizations-table"]')
    expect(table.findAll('tr[data-row-key]')).toHaveLength(2)
    expect(hrefs()).toEqual(expect.arrayContaining(['/dashboard/organizations/org-line-01', '/dashboard/organizations/org-line-02']))
    await wrapper.find('input[type="search"]').setValue('line-02')
    expect(table.findAll('tr[data-row-key]')).toHaveLength(1)
  })
})

describe('task page /dashboard/tasks/<id | key>', () => {
  it('renders the task by key with its status, facts and linked tickets', { timeout: 30000 }, async () => {
    const { wrapper, hrefs } = await taskPage('/dashboard/tasks/TASK-000001')
    expect(wrapper.find('[data-testid="task-title"]').text()).toBe('Replace gripper pads')
    expect(wrapper.find('[data-testid="task-status"]').text()).toBe('To do')
    expect(wrapper.text()).toContain('Overdue')
    expect(wrapper.find('[data-testid="task-facts"]').text()).toContain('TASK-000001')
    const tickets = wrapper.find('[data-testid="task-tickets"]')
    expect(tickets.text()).toContain('TKT-000042')
    expect(tickets.text()).toContain('Blocks closure')
    expect(hrefs()).toEqual(expect.arrayContaining(['/dashboard/tickets/t-42', '/dashboard/tasks']))
    // A task linked to tickets cannot be deleted from here either.
    expect(wrapper.find('[data-testid="task-delete"]').attributes('disabled')).toBeDefined()
  })

  it('resolves the record id too', async () => {
    const { wrapper } = await taskPage(`/dashboard/tasks/${tasks[1]!.id}`)
    expect(wrapper.find('[data-testid="task-title"]').text()).toBe('Order spare belt')
    expect(wrapper.find('[data-testid="task-delete"]').attributes('disabled')).toBeUndefined()
  })

  it('saves edits only when something changed, and moves the task between states', async () => {
    const { wrapper } = await taskPage('/dashboard/tasks/TASK-000001')
    const save = wrapper.find('[data-testid="task-save"]')
    expect(save.attributes('disabled')).toBeDefined()
    await wrapper.find('#task-title').setValue('Replace both gripper pads')
    expect(save.attributes('disabled')).toBeUndefined()
    await wrapper.find('[data-testid="task-form"]').trigger('submit')
    await flushPromises()
    const put = fetchMock.mock.calls.find(([, o]) => o?.method === 'PUT')!
    expect(put[0]).toBe(`/api/v1/tasks/${tasks[0]!.id}`)
    expect(put[1].body).toMatchObject({ title: 'Replace both gripper pads', priority: 'High', severity: 'Major', clearDueAt: false })
    // An unchanged assignee is not sent (a person's name sent back as text would turn them into free text).
    expect(put[1].body).not.toHaveProperty('assignee')
    expect(put[1].body).not.toHaveProperty('assigneeUserId')

    await wrapper.find('[data-testid="task-move"]').findAll('[role="radio"]').find(b => b.text() === 'Done')!.trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tasks/${tasks[0]!.id}/move`, { method: 'POST', body: { status: 'Done', sortOrder: undefined } })
    expect(wrapper.find('[data-testid="task-status"]').text()).toBe('Done')
  })

  it('an unknown task is a not-found page linking back to the board', async () => {
    const { wrapper } = await taskPage('/dashboard/tasks/TASK-999999')
    expect(wrapper.find('[data-page-state="not-found"]').text()).toContain('TASK-999999')
    expect(wrapper.find('[data-testid="page-state-back"]').attributes('href')).toBe('/dashboard/tasks')
  })
})

describe('Lua script page /dashboard/scripts/<id>', () => {
  it('renders the script: state, last error, schedule, run history and read-only source', { timeout: 30000 }, async () => {
    const { wrapper, hrefs } = await scriptPage('/dashboard/scripts/scr-1')
    expect(wrapper.find('[data-testid="script-title"]').text()).toBe('Nightly torque audit')
    expect(wrapper.find('[data-testid="script-state"]').text()).toBe('Enabled')
    expect(wrapper.find('[data-testid="script-last-error"]').text()).toContain('attempt to index a nil value')
    const sched = wrapper.find('[data-testid="script-schedule"]').text()
    expect(sched).toContain('Active')
    expect(sched).toContain('Europe/Budapest')
    expect(sched).toContain('30 s')
    expect(wrapper.find('[data-run-history]').attributes('data-run-history')).toBe('scr-1')
    expect(wrapper.find('[data-testid="script-source"]').text()).toBe('local x = 1\nreturn x')
    expect(wrapper.find('[data-testid="script-facts"]').text()).toContain('Scheduled')
    // Editing stays in the workbench, addressed by ?script=
    expect(wrapper.find('[data-testid="script-edit"]').attributes('href')).toBe('/dashboard/scripts?script=scr-1')
    expect(hrefs()).toContain('/dashboard/scripts')
  })

  it('"Run now" runs the scheduled script and re-reads its schedule', async () => {
    const { wrapper } = await scriptPage('/dashboard/scripts/scr-1')
    await wrapper.find('[data-testid="script-run"]').trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([url, o]) => /scr-1\/schedule\/run-now$/.test(url) && o?.method === 'POST')).toBe(true)
    expect(fetchMock.mock.calls.filter(([url]) => /scr-1\/schedule$/.test(url)).length).toBeGreaterThan(1)
  })

  it('a script without a schedule says how it runs and offers no "Run now"', async () => {
    const { wrapper } = await scriptPage('/dashboard/scripts/scr-2')
    expect(wrapper.find('[data-testid="script-state"]').text()).toBe('Disabled')
    expect(wrapper.find('[data-testid="script-schedule"]').text()).toContain('runs on its trigger')
    expect(wrapper.find('[data-testid="script-run"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="script-facts"]').text()).toContain('Global (platform-owned)')
  })

  it('an unknown script is a not-found page linking back to the workbench', async () => {
    const { wrapper } = await scriptPage('/dashboard/scripts/nope')
    expect(wrapper.find('[data-page-state="not-found"]').text()).toContain('nope')
    expect(wrapper.find('[data-testid="page-state-back"]').attributes('href')).toBe('/dashboard/scripts')
  })
})
