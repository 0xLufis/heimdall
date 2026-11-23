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

import {
  closureBlockedTasks,
  closureGate,
  statusCategoryClass,
  statusChangeErrorMessage,
  supportsTaskLinks,
  type TicketTaskLink
} from '~/utils/taskTracking'
import ticketLinksIndex from '~~/server/api/tickets/[id]/task-links/index'
import ticketLinksPath from '~~/server/api/tickets/[id]/task-links/[...path]'
import tasksIndex from '~~/server/api/tasks/index'
import tasksPath from '~~/server/api/tasks/[...path]'
import trackersPath from '~~/server/api/integrations/task-trackers/[...path]'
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
    expect(historyValueText(false)).toBe('false')
    expect(historyValueText(0)).toBe('0')
  })
})

describe('task tracking BFF routes', () => {
  it.each([
    ['GET', '', false], ['POST', '', true]
  ])('ticket links %s / goes to the backend as the caller (policy: %s)', async (method, _path, write) => {
    await expect(ticketLinksIndex(event(method, { id: TICKET }))).resolves.toBe('proxied')
    expect(proxyToBackend).toHaveBeenCalledWith(expect.anything(), `v1/tickets/${TICKET}/task-links`, '', 'TaskLinksProxy')
    expect(requirePolicy).toHaveBeenCalledTimes(write ? 1 : 0)
  })

  it.each([
    ['POST', 'create'], ['POST', 'refresh'], ['PATCH', LINK], ['DELETE', LINK], ['POST', `${LINK}/refresh`]
  ])('ticket links %s %s needs MaintenanceOperations', async (method, path) => {
    await expect(ticketLinksPath(event(method, { id: TICKET, path }))).resolves.toBe('proxied')
    expect(requirePolicy).toHaveBeenCalledWith(expect.anything(), 'MaintenanceOperations')
    expect(proxyToBackend).toHaveBeenCalledWith(expect.anything(), `v1/tickets/${TICKET}/task-links`, path, 'TaskLinksProxy')
  })

  it('refuses unknown routes and BFF-only tickets without calling the backend', async () => {
    for (const [method, params] of [
      ['GET', { id: TICKET, path: 'create' }], ['PUT', { id: TICKET, path: LINK }], ['DELETE', { id: TICKET, path: 'MAINT-7' }],
      ['GET', { id: TICKET, path: '../../admin' }], ['GET', { id: 'TKT-000001', path: '' }]
    ] as const) {
      await expect(ticketLinksPath(event(method, params))).rejects.toMatchObject({ statusCode: 404 })
    }
    expect(proxyToBackend).not.toHaveBeenCalled()
  })

  it('passes the task board and tracker connections through with their policies', async () => {
    await tasksIndex(event('GET', {}))
    expect(proxyToBackend).toHaveBeenLastCalledWith(expect.anything(), 'v1/tasks', '', 'TaskBoardProxy')
    await tasksPath(event('POST', { path: `${LINK}/move` }))
    expect(requirePolicy).toHaveBeenLastCalledWith(expect.anything(), 'MaintenanceOperations')
    await trackersPath(event('POST', { path: `${LINK}/webhook-secret` }))
    expect(requirePolicy).toHaveBeenLastCalledWith(expect.anything(), 'FunctionalSettingsManagement')
    expect(proxyToBackend).toHaveBeenLastCalledWith(expect.anything(), 'v1/integrations/task-trackers', `${LINK}/webhook-secret`, 'TaskTrackerProxy')
    await expect(trackersPath(event('POST', { path: `${LINK}/secrets` }))).rejects.toMatchObject({ statusCode: 404 })
  })

  it.each([
    ['GET', 'overview', null], ['GET', 'mention-targets', null], ['GET', `${LINK}/comments`, null],
    ['POST', `${LINK}/blockers`, 'MaintenanceOperations'], ['DELETE', `${LINK}/blockers/${TICKET}`, 'MaintenanceOperations'],
    ['DELETE', `${LINK}/blockers/TASK-000012`, 'MaintenanceOperations'], ['POST', `${LINK}/comments`, 'MaintenanceOperations'],
    ['PUT', `${LINK}/comments/${TICKET}`, 'MaintenanceOperations'], ['DELETE', `${LINK}/comments/${TICKET}`, 'MaintenanceOperations']
  ])('task board relations %s %s pass through as the caller', async (method, path, policy) => {
    await expect(tasksPath(event(method, { path }))).resolves.toBe('proxied')
    expect(proxyToBackend).toHaveBeenLastCalledWith(expect.anything(), 'v1/tasks', path, 'TaskBoardProxy')
    if (policy) expect(requirePolicy).toHaveBeenLastCalledWith(expect.anything(), policy)
    else expect(requirePolicy).not.toHaveBeenCalled()
  })

  it('refuses task board paths outside the allow-list', async () => {
    for (const [method, path] of [
      ['POST', 'overview'], ['DELETE', `${LINK}/blockers/../../admin`], ['PATCH', `${LINK}/comments/${TICKET}`],
      ['GET', `${LINK}/blockers`], ['DELETE', `${LINK}/comments/not-a-guid`]
    ] as const) {
      await expect(tasksPath(event(method, { path }))).rejects.toMatchObject({ statusCode: 404 })
    }
    expect(proxyToBackend).not.toHaveBeenCalled()
  })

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
      if (url === '/api/integrations/task-trackers') return [{ id: 'c-1', name: 'Plant Jira', provider: 'jira', enabled: true }]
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
  afterEach(() => vi.unstubAllGlobals())

  const mountPanel = () => mount(TicketLinkedTasksPanel, { props: { ticketId: TICKET, ticketStatus: 'Resolved' } })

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
    expect(fetchMock).toHaveBeenCalledWith(`/api/tickets/${TICKET}/task-links/${LINK}`, { method: 'PATCH', body: { blocksClosure: false } })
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
    expect(fetchMock).toHaveBeenCalledWith(`/api/tickets/${TICKET}/task-links`, {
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
    organizationId: null, createdBy: 'tech', createdAt: '2026-11-14T08:00:00Z', updatedAt: '2026-11-14T08:00:00Z', completedAt: null,
    linkedTickets: linked ? [{ ticketId: TICKET, ticketNumber: 'TKT-000042', title: 'Gripper', status: 'Resolved', blocksClosure: true }] : []
  })

  afterEach(() => vi.unstubAllGlobals())

  it('shows the three columns and moving a task to Done reports the closed ticket', async () => {
    const fetchMock = vi.fn(async (url: string, options?: { method?: string; body?: any }) => {
      if (url === '/api/tasks' && !options?.method) return [task('a', 'TASK-000001', 'ToDo', true), task('b', 'TASK-000002', 'Done')]
      if (url === '/api/tasks/a/move') {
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
    expect(fetchMock).toHaveBeenCalledWith('/api/tasks/a/move', { method: 'POST', body: { status: 'Done', sortOrder: undefined } })
    expect(wrapper.find('[data-testid="task-column-Done"]').text()).toContain('TASK-000001')
  })
})
