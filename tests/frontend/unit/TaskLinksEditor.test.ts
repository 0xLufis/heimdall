import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h } from 'vue'
import TaskLinksEditor from '~/components/tasks/TaskLinksEditor.vue'
import { SHARED_TASK_READ_ONLY_REASON, taskReadOnlyReason, type TaskBoardTask, type TaskRef } from '~/utils/taskTracking'

/**
 * Linking from the task's side (board side panel, task page): tickets are linked, switched between blocking and not
 * blocking and unlinked through the ticket's link that points at this task; "Blocks" adds and removes the dependency
 * on the other task; every change re-reads the task, and a refusal shows the server's message and changes nothing.
 */
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), toast) }))

const ID = (n: number) => `7b0f3b0e-0000-4000-8000-${String(n).padStart(12, '0')}`
const TICKET = '9c1d0000-0000-4000-8000-000000000001'
const ref = (n: number): TaskRef => ({ id: ID(n), key: `TASK-00000${n}`, title: `Task ${n}`, status: 'ToDo', assignee: null })
function task(n: number, overrides: Partial<TaskBoardTask> = {}): TaskBoardTask {
  return {
    id: ID(n), taskKey: `TASK-00000${n}`, title: `Task ${n}`, description: null, status: 'ToDo', priority: 'Medium', severity: 'Moderate',
    assignee: null, dueAt: null, sortOrder: n, organizationId: 'org-1', createdBy: 'tech', createdAt: '2026-11-14T08:00:00Z',
    updatedAt: '2026-11-14T08:00:00Z', completedAt: null, linkedTickets: [], assigneeUserId: null, blockedBy: [], blocks: [], isBlocked: false,
    mentions: [], unresolvedMentions: [], commentCount: 0, ...overrides
  }
}
const NuxtLink = defineComponent({ props: ['to'], setup: (props, { slots }) => () => h('a', { href: String(props.to) }, slots.default?.()) })
const linked = { ticketId: TICKET, ticketNumber: 'TKT-000007', title: 'Coolant leak', status: 'InProgress', blocksClosure: true }

describe('TaskLinksEditor', () => {
  let calls: Array<{ method: string, url: string, body?: unknown }>
  let refusal: Error | null

  beforeEach(() => {
    calls = []
    refusal = null
    vi.stubGlobal('$fetch', vi.fn(async (url: string, options?: { method?: string, body?: unknown }) => {
      const method = options?.method ?? 'GET'
      calls.push({ method, url, body: options?.body })
      if (method !== 'GET' && refusal) throw refusal
      if (url === `/api/v1/tickets/${TICKET}/task-links` && method === 'GET') {
        return { ticketId: TICKET, ticketStatus: 'InProgress', canClose: false, closureBlockedReason: null, links: [
          { id: 'link-other', provider: 'heimdall', externalKey: 'TASK-000009', externalId: ID(9), blocksClosure: true },
          { id: 'link-mine', provider: 'heimdall', externalKey: 'TASK-000001', externalId: ID(1), blocksClosure: true }
        ] }
      }
      if (url === `/api/v1/tasks/${ID(1)}` && method === 'GET') return task(1, { title: 'Re-read' })
      return {}
    }))
    toast.error.mockClear()
  })
  afterEach(() => vi.unstubAllGlobals())

  const mountEditor = (t: TaskBoardTask, sections?: Array<'tickets' | 'blockedBy' | 'blocks'>) =>
    mount(TaskLinksEditor, { props: { task: t, tasks: [t, task(2), task(3)], ...(sections ? { sections } : {}) }, global: { stubs: { NuxtLink } } })
  const writes = () => calls.filter(c => c.method !== 'GET')

  it('unlinks a ticket through the ticket\'s link that points at this task, then emits the re-read task', async () => {
    const wrapper = mountEditor(task(1, { linkedTickets: [linked] }))
    await wrapper.get('[data-testid="task-link-ticket-remove-TKT-000007"]').trigger('click')
    await flushPromises()
    expect(writes()).toEqual([{ method: 'DELETE', url: `/api/v1/tickets/${TICKET}/task-links/link-mine`, body: undefined }])
    expect(wrapper.emitted('updated')?.[0]?.[0]).toMatchObject({ id: ID(1), title: 'Re-read' })
  })

  it('switches whether the task blocks closing the ticket', async () => {
    const wrapper = mountEditor(task(1, { linkedTickets: [linked] }))
    const toggle = wrapper.get('[data-testid="task-link-ticket-blocking-TKT-000007"]')
    expect(toggle.attributes('aria-pressed')).toBe('true')
    await toggle.trigger('click')
    await flushPromises()
    expect(writes()).toEqual([{ method: 'PATCH', url: `/api/v1/tickets/${TICKET}/task-links/link-mine`, body: { blocksClosure: false } }])
  })

  it('removes a dependency of a waiting task on that task, not on this one', async () => {
    const wrapper = mountEditor(task(1, { blocks: [ref(2)] }))
    await wrapper.get('[data-testid="task-link-blocked-remove-TASK-000002"]').trigger('click')
    await flushPromises()
    expect(writes()).toEqual([{ method: 'DELETE', url: `/api/v1/tasks/${ID(2)}/blockers/${ID(1)}`, body: undefined }])
    expect(wrapper.emitted('updated')).toHaveLength(1)
  })

  it('shows the server\'s refusal and emits nothing', async () => {
    refusal = Object.assign(new Error('409'), { statusCode: 409, data: { codeName: 'TaskDependencyCycle', message: 'TASK-000001 already waits for TASK-000002.' } })
    const wrapper = mountEditor(task(1, { blockedBy: [ref(2)] }))
    await wrapper.get('[data-testid="task-link-blocker-remove-TASK-000002"]').trigger('click')
    await flushPromises()
    expect(toast.error).toHaveBeenCalledWith('TASK-000001 already waits for TASK-000002.')
    expect(wrapper.emitted('updated')).toBeUndefined()
  })

  it('shows only the requested sections, without their headings when there is one', () => {
    const wrapper = mountEditor(task(1), ['tickets'])
    expect(wrapper.find('[data-testid="task-links-tickets"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="task-links-blocked-by"]').exists()).toBe(false)
    expect(wrapper.find('h3').exists()).toBe(false)
    expect(wrapper.text()).toContain('Not linked to a ticket.')
  })

  it('lists a shared task\'s dependencies without add or remove actions for a viewer who may not change it (review r8 C3)', async () => {
    const shared = task(1, { organizationId: null, blockedBy: [ref(2)], blocks: [ref(3)], linkedTickets: [linked] })
    const wrapper = mount(TaskLinksEditor, {
      props: { task: shared, tasks: [shared], readOnlyReason: SHARED_TASK_READ_ONLY_REASON },
      global: { stubs: { NuxtLink } }
    })
    expect(wrapper.get('[data-testid="task-links-read-only"]').text()).toBe(SHARED_TASK_READ_ONLY_REASON)
    expect(wrapper.text()).toContain('Task 2')
    expect(wrapper.text()).toContain('Task 3')
    for (const id of ['task-link-blocker-remove-TASK-000002', 'task-link-blocked-remove-TASK-000003', 'task-link-blocker-picker', 'task-link-blocked-picker', 'task-link-blocker-submit', 'task-link-blocked-submit']) {
      expect(wrapper.find(`[data-testid="${id}"]`).exists(), id).toBe(false)
    }
    // A ticket link belongs to the ticket: it stays editable.
    expect(wrapper.find('[data-testid="task-link-ticket-remove-TKT-000007"]').exists()).toBe(true)
  })
})

describe('taskReadOnlyReason', () => {
  it('makes a shared task read-only for organisation users only', () => {
    expect(taskReadOnlyReason({ organizationId: null }, false)).toBe(SHARED_TASK_READ_ONLY_REASON)
    expect(taskReadOnlyReason({ organizationId: '' }, false)).toBe(SHARED_TASK_READ_ONLY_REASON)
    expect(taskReadOnlyReason({ organizationId: null }, true)).toBeNull()
    expect(taskReadOnlyReason({ organizationId: 'org-1' }, false)).toBeNull()
    expect(taskReadOnlyReason(null, false)).toBeNull()
  })
})
