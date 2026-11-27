import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'

// BFF route dependencies: the backend proxy (as the caller) and the policy check.
const { proxyToBackend, proxyToBackendAnonymous, requirePolicy } = vi.hoisted(() => ({
  proxyToBackend: vi.fn(async (..._args: unknown[]) => 'proxied'),
  proxyToBackendAnonymous: vi.fn(async (..._args: unknown[]) => 'forwarded'),
  requirePolicy: vi.fn(async (..._args: unknown[]) => undefined)
}))
vi.mock('~~/server/utils/backendProxy', () => ({ proxyToBackend, proxyToBackendAnonymous }))
vi.mock('~~/server/utils/authz', () => ({ requirePolicy }))
// The viewer's role: lifting a closure gate needs DelegationManagement (review r9 A-6).
const viewer = vi.hoisted(() => ({ role: 'lead_engineer' }))
vi.mock('~/composables/useAuthSession', async () => {
  const { computed } = await import('vue')
  const actual = await vi.importActual<typeof import('~/composables/useAuthSession')>('~/composables/useAuthSession')
  return { ...actual, useAuthSession: () => ({ ...actual.useAuthSession(), userRole: computed(() => viewer.role) }) }
})

import {
  closureBlockedTasks,
  closureGate,
  statusCategoryClass,
  statusChangeErrorMessage,
  supportsTaskLinks,
  type TicketTaskLink
} from '~/utils/taskTracking'
import webhook from '~~/server/api/integrations/task-trackers/webhooks/[id].post'
import { isPublicApiPath } from '~~/server/middleware/03.apiAuth'
import TicketLinkedTasksPanel from '~/components/tickets/TicketLinkedTasksPanel.vue'
import { historyFieldLabel, historyValueText } from '~/utils/ticketHistory'

const TICKET = '11111111-2222-4333-8444-555555555555'
const LINK = '66666666-7777-4888-8999-000000000000'

function link(overrides: Partial<TicketTaskLink> = {}): TicketTaskLink {
  return {
    id: LINK, ticketId: TICKET, provider: 'jira', connectionId: 'c-1', connectionName: 'Plant Jira',
    externalKey: 'MAINT-7', externalId: '10001', url: 'https://acme.atlassian.net/browse/MAINT-7', title: 'Replace gripper',
    status: 'In Progress', statusCategory: 'InProgress', assignee: null, blocksClosure: true,
    lastSyncedAt: null, lastSyncError: null, createdBy: 'tech', createdAt: '2026-11-14T08:00:00Z',
    ...overrides
  }
}

const event = (method: string, params: Record<string, unknown>, headers: Record<string, string> = {}, url = '/') =>
  ({ method, context: { params }, node: { req: { method, url, headers: { ...headers } } } }) as any

beforeEach(() => {
  proxyToBackend.mockClear()
  requirePolicy.mockClear()
  proxyToBackendAnonymous.mockClear()
})

describe('closure gate helpers', () => {
  it('lets a ticket close only when every blocking link is done', () => {
    expect(closureGate([]).canClose).toBe(true)
    expect(closureGate([link({ statusCategory: 'Done' })]).canClose).toBe(true)
    expect(closureGate([link({ blocksClosure: false })]).canClose).toBe(true)
    const blocked = closureGate([link(), link({ id: 'x', externalKey: 'TASK-000002', status: null, statusCategory: 'Unknown' })])
    expect(blocked.canClose).toBe(false)
    expect(blocked.reason).toContain('MAINT-7 (In Progress)')
    expect(blocked.reason).toContain('TASK-000002 (Unknown)')
  })

  it('reads the open tasks of a 409 relayed by the BFF', () => {
    const relayed = { statusCode: 409, data: { statusMessage: 'blocked', data: { codeName: 'TicketClosureBlocked', openTasks: [{ key: 'MAINT-7' }] } } }
    expect(closureBlockedTasks(relayed)).toEqual([{ key: 'MAINT-7' }])
    expect(statusChangeErrorMessage(relayed)).toBe('The ticket cannot be closed yet: linked task(s) MAINT-7 not done.')
    expect(closureBlockedTasks({ statusCode: 400, data: { message: 'nope' } })).toBeNull()
    expect(statusChangeErrorMessage({ statusCode: 400, data: { message: 'nope' } })).toBe('nope')
  })

  it('styles categories and knows which tickets can have links', () => {
    expect(statusCategoryClass('Done')).toContain('emerald')
    expect(statusCategoryClass('Unknown')).toContain('amber')
    expect(supportsTaskLinks(TICKET)).toBe(true)
    expect(supportsTaskLinks('TKT-000001')).toBe(false)
  })
})

describe('ticket history entries of task links', () => {
  it('labels the backend-written link fields and shows a missing side as none', () => {
    // TicketTaskLinkService: linking writes old null -> new key, unlinking old key -> new null.
    expect(historyFieldLabel('linkedTask')).toBe('linked task')
    expect(historyFieldLabel('linkedTaskBlocksClosure')).toBe('linked task blocks closure')
    expect(historyFieldLabel('status')).toBe('status')
    expect(historyValueText(null)).toBe('none')
    expect(historyValueText(undefined)).toBe('none')
    expect(historyValueText('MAINT-7')).toBe('MAINT-7')
    expect(historyValueText(false)).toBe('No') // a boolean reads as a word in the current language, never as none
    expect(historyValueText(0)).toBe('0')
  })
})

// The task board, tracker connections and ticket task links are called on /api/v1 directly; only the
// anonymous webhook relay is a BFF route.
describe('task tracker webhook relay', () => {
  it('forwards tracker webhooks publicly but without session credentials', async () => {
    expect(isPublicApiPath(`/api/integrations/task-trackers/webhooks/${LINK}`)).toBe(true)
    expect(isPublicApiPath('/api/integrations/task-trackers')).toBe(false)
    expect(isPublicApiPath('/api/tasks')).toBe(false)

    await expect(webhook(event('POST', { id: LINK.toUpperCase() }))).resolves.toBe('forwarded')
    expect(proxyToBackendAnonymous).toHaveBeenCalledWith(expect.anything(), 'v1/integrations/task-trackers/webhooks', LINK, 'TaskTrackerWebhook')
    expect(proxyToBackend).not.toHaveBeenCalled()

    expect(() => webhook(event('POST', { id: 'not-a-guid' }))).toThrow(expect.objectContaining({ statusCode: 404 }))
  })
})

describe('TicketLinkedTasksPanel', () => {
  let fetchMock: ReturnType<typeof vi.fn>

  beforeEach(() => {
    fetchMock = vi.fn(async (url: string, options?: { method?: string; body?: any }) => {
      if (url === '/api/v1/integrations/task-trackers') return [{ id: 'c-1', name: 'Plant Jira', provider: 'jira', enabled: true }]
      if (url.endsWith('/task-links') && !options?.method) {
        return { ticketId: TICKET, ticketStatus: 'Resolved', canClose: false, closureBlockedReason: 'x', links: [link()] }
      }
      if (url.endsWith(`/task-links/${LINK}`) && options?.method === 'PATCH') return link({ blocksClosure: options.body.blocksClosure })
      if (url.endsWith('/task-links/refresh')) {
        return { ticketId: TICKET, ticketStatus: 'Closed', canClose: true, closureBlockedReason: null, links: [link({ status: 'Done', statusCategory: 'Done' })] }
      }
      if (url.endsWith('/task-links') && options?.method === 'POST') return link({ id: 'n', externalKey: 'TASK-000003', provider: 'heimdall', connectionId: null, statusCategory: 'ToDo' })
      throw new Error(`unexpected ${options?.method ?? 'GET'} ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => { vi.unstubAllGlobals(); viewer.role = 'lead_engineer' })

  const mountPanel = () => mount(TicketLinkedTasksPanel, { props: { ticketId: TICKET, ticketStatus: 'Resolved' } })

  it('lets only leads and managers unblock or unlink a blocking task that is not done', async () => {
    viewer.role = 'technician'
    const wrapper = mountPanel()
    await flushPromises()
    const toggle = wrapper.find('[data-testid="linked-task-blocking-MAINT-7"]')
    const unlink = wrapper.find('[data-testid="linked-task-unlink-MAINT-7"]')
    expect(toggle.attributes('disabled')).toBeDefined()
    expect(unlink.attributes('disabled')).toBeDefined()
    expect(toggle.attributes('title')).toContain('Lead Engineer')
    await toggle.trigger('click')
    await flushPromises()
    expect(fetchMock).not.toHaveBeenCalledWith(expect.stringContaining(`/task-links/${LINK}`), expect.objectContaining({ method: 'PATCH' }))
  })

  it('shows the links with status chips and reports the closure gate', async () => {
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.find('[data-testid="linked-task-MAINT-7"]').text()).toContain('In Progress')
    expect(wrapper.find('[data-status-category="InProgress"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="linked-tasks-gate"]').text()).toContain('MAINT-7')
    const gates = wrapper.emitted('gate')!.map(e => e[0] as { canClose: boolean })
    expect(gates.at(-1)!.canClose).toBe(false)
  })

  it('un-blocking a task releases the gate', async () => {
    const wrapper = mountPanel()
    await flushPromises()
    await wrapper.find('[data-testid="linked-task-blocking-MAINT-7"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tickets/${TICKET}/task-links/${LINK}`, { method: 'PATCH', body: { blocksClosure: false } })
    expect((wrapper.emitted('gate')!.at(-1)![0] as { canClose: boolean }).canClose).toBe(true)
    expect(wrapper.find('[data-testid="linked-tasks-gate"]').exists()).toBe(false)
  })

  it('refresh reports a ticket the tasks closed', async () => {
    const wrapper = mountPanel()
    await flushPromises()
    await wrapper.find('[data-testid="linked-tasks-refresh"]').trigger('click')
    await flushPromises()
    expect(wrapper.emitted('ticket-changed')).toEqual([['Closed']])
    expect((wrapper.emitted('gate')!.at(-1)![0] as { canClose: boolean }).canClose).toBe(true)
  })

  it('links a board task by key', async () => {
    const wrapper = mountPanel()
    await flushPromises()
    await wrapper.find('[data-testid="linked-tasks-link"]').trigger('click')
    await wrapper.find('[data-testid="linked-tasks-key"]').setValue('task-000003')
    await wrapper.find('[data-testid="linked-tasks-submit"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/v1/tickets/${TICKET}/task-links`, {
      method: 'POST', body: { keyOrUrl: 'task-000003', connectionId: null, provider: 'heimdall', blocksClosure: true }
    })
    expect(wrapper.find('[data-testid="linked-task-TASK-000003"]').exists()).toBe(true)
  })

  it('does not call the backend for BFF-only tickets', async () => {
    const wrapper = mount(TicketLinkedTasksPanel, { props: { ticketId: 'TKT-LOCAL-1', readonly: true } })
    await flushPromises()
    expect(fetchMock).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('once the ticket is stored in the backend')
  })
})

describe('task board page', () => {
  const task = (id: string, key: string, status: 'ToDo' | 'InProgress' | 'Done', linked = false) => ({
    id, taskKey: key, title: `Task ${key}`, description: null, status, assignee: 'ada', dueAt: null, sortOrder: 1,
    // An organisation's task: a shared one (null) is read-only for the default (organisation) role.
    organizationId: 'org-1', createdBy: 'tech', createdAt: '2026-11-14T08:00:00Z', updatedAt: '2026-11-14T08:00:00Z', completedAt: null,
    linkedTickets: linked ? [{ ticketId: TICKET, ticketNumber: 'TKT-000042', title: 'Gripper', status: 'Resolved', blocksClosure: true }] : []
  })

  afterEach(() => vi.unstubAllGlobals())

  it('shows the three columns and moving a task to Done reports the closed ticket', async () => {
    const fetchMock = vi.fn(async (url: string, options?: { method?: string; body?: any }) => {
      if (url === '/api/v1/tasks' && !options?.method) return [task('a', 'TASK-000001', 'ToDo', true), task('b', 'TASK-000002', 'Done')]
      if (url === '/api/v1/tasks/a/move') {
        return { ...task('a', 'TASK-000001', options!.body.status, true), linkedTickets: [{ ticketId: TICKET, ticketNumber: 'TKT-000042', title: 'Gripper', status: 'Closed', blocksClosure: true }] }
      }
      throw new Error(`unexpected ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
    vi.stubGlobal('definePageMeta', vi.fn())
    const { createRouter, createMemoryHistory } = await import('vue-router')
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { template: '<div />' } }] })
    await router.push('/dashboard/tasks')
    const { default: TasksPage } = await import('~/pages/dashboard/tasks/index.vue')
    const wrapper = mount(TasksPage, { global: { plugins: [router], stubs: { NuxtLink: { template: '<a><slot /></a>' } } } })
    await flushPromises()

    expect(wrapper.find('[data-testid="task-column-ToDo"]').text()).toContain('TASK-000001')
    expect(wrapper.find('[data-testid="task-column-ToDo"]').text()).toContain('TKT-000042')
    expect(wrapper.find('[data-testid="task-column-Done"]').text()).toContain('TASK-000002')

    await wrapper.find('[data-testid="task-card-TASK-000001"] select').setValue('Done')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/tasks/a/move', { method: 'POST', body: { status: 'Done', sortOrder: undefined } })
    expect(wrapper.find('[data-testid="task-column-Done"]').text()).toContain('TASK-000001')
  })
})
