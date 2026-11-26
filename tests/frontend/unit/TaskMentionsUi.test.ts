import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, nextTick, ref as stateRef } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import MentionText from '~/components/tasks/MentionText.vue'
import MentionTextarea from '~/components/tasks/MentionTextarea.vue'
import { mentionContext } from '~/utils/taskMentions'
import { getContextData } from '~/utils/contextMenuDirective'
import type { MentionCandidate, TaskBoardTask } from '~/utils/taskTracking'

/** Mentions in the task views: rendering (chips, unresolved text, code, no HTML), the @ picker, the mentions filter. */
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), toast) }))
vi.mock('~/services/maintenance', () => ({ getMaintenanceService: () => ({ subscribeToEvents: () => () => {} }) }))

const M1 = '0f1e2d3c-4b5a-4987-8654-3210fedcba98'
const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (p, { slots, attrs }) => () => h('a', { ...attrs, href: p.to }, slots.default?.()) })

async function withRouter() {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] })
  await router.push('/dashboard/tasks/TASK-000001')
  return router
}

describe('MentionText', () => {
  it('renders resolved mentions as links with the current name, unresolved ones as muted text, code literally', async () => {
    const router = await withRouter()
    const text = `Bearing for @[Line 1 press](station:${M1}) ask @[Bob](user:u-bob) <b>now</b> \`@[x](machine:${M1})\``
    const wrapper = mount(MentionText, {
      props: { text, mentions: [{ kind: 'machine', id: M1, label: 'L1 press', url: null }] },
      global: { plugins: [router], stubs: { NuxtLink } }
    })
    const links = wrapper.findAll('a')
    expect(links).toHaveLength(1)
    expect(links[0]!.attributes('href')).toBe(`/dashboard/machines/${M1}`)
    expect(links[0]!.text()).toContain('L1 press')
    expect(wrapper.find('[data-mention-unresolved]').text()).toBe('@Bob')
    expect(wrapper.find('code').text()).toBe(`@[x](machine:${M1})`)
    // User text is text: no element was created from it.
    expect(wrapper.find('b').exists()).toBe(false)
    expect(wrapper.text()).toContain('<b>now</b>')
    // The chip's right-click menu offers the tasks mentioning the station.
    const data = getContextData(links[0]!.element)!
    expect(data).toMatchObject({ entityType: 'machine', machineId: M1 })
    data.commands![0]!.run()
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe(`/dashboard/tasks?mentions=machine%3A${M1}`)
  })

  it('maps every kind to a context menu entity', () => {
    const run = () => {}
    expect(mentionContext('client', 'c1', 'CPC-1', run)).toMatchObject({ entityType: 'controller', controllerId: 'c1' })
    expect(mentionContext('part', 'p1', 'Bearing', run)).toMatchObject({ entityType: 'inventory', link: '/dashboard/inventory/p1' })
    expect(mentionContext('personnel-group', 'g1', 'Shift 1', run)).toMatchObject({ entityType: 'general', kindLabel: 'Personnel group', link: '/dashboard/personnel-groups/g1' })
  })
})

describe('MentionTextarea: the @ picker', () => {
  const candidates: MentionCandidate[] = [
    { kind: 'user', id: 'u-ada', label: 'Ada Lovelace', detail: 'ada@plant.org', url: null, score: 1, token: '@[Ada Lovelace](user:u-ada)' },
    { kind: 'machine', id: M1, label: 'Line 1 press', detail: 'Line 1', url: null, score: 0.8, token: `@[Line 1 press](machine:${M1})` }
  ]
  let fetchMock: ReturnType<typeof vi.fn>
  beforeEach(() => {
    vi.useFakeTimers()
    fetchMock = vi.fn(async () => candidates)
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
  })

  async function typeInto(wrapper: ReturnType<typeof mount>, value: string) {
    const el = wrapper.find('textarea').element as HTMLTextAreaElement
    el.value = value
    el.setSelectionRange(value.length, value.length)
    await wrapper.find('textarea').trigger('input')
    await wrapper.setProps({ modelValue: value })
  }

  it('asks the server once after typing stops, narrows by kind, and inserts the picked token with the keyboard', async () => {
    const wrapper = mount(MentionTextarea, { props: { modelValue: '', debounceMs: 250 }, attachTo: document.body })
    await typeInto(wrapper, 'Ask @a')
    expect(wrapper.find('[data-testid="mention-picker"]').text()).toContain('Type two or more characters')
    await typeInto(wrapper, 'Ask @ad')
    await typeInto(wrapper, 'Ask @ada')
    expect(fetchMock).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(300)
    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/tasks/mention-targets', { query: { q: 'ada', kinds: undefined, limit: 5 } })
    expect(wrapper.findAll('[role="option"]')).toHaveLength(2)

    await wrapper.find('[data-testid="mention-kinds"]').findAll('[role="radio"]').find(c => c.text() === 'People')!.trigger('click')
    await vi.advanceTimersByTimeAsync(300)
    expect(fetchMock).toHaveBeenLastCalledWith('/api/v1/tasks/mention-targets', { query: { q: 'ada', kinds: 'user', limit: 10 } })

    await wrapper.find('textarea').trigger('keydown', { key: 'ArrowDown' })
    expect(wrapper.findAll('[role="option"]')[1]!.attributes('aria-selected')).toBe('true')
    await wrapper.find('textarea').trigger('keydown', { key: 'ArrowUp' })
    await wrapper.find('textarea').trigger('keydown', { key: 'Enter' })
    await nextTick()
    expect(wrapper.emitted('update:modelValue')!.at(-1)).toEqual(['Ask @[Ada Lovelace](user:u-ada) '])
    expect(wrapper.find('[data-testid="mention-picker"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('Escape closes the picker for this @, a click picks, Ctrl+Enter submits', async () => {
    const wrapper = mount(MentionTextarea, { props: { modelValue: '', debounceMs: 10 }, attachTo: document.body })
    await typeInto(wrapper, '@li')
    await vi.advanceTimersByTimeAsync(20)
    await wrapper.find('textarea').trigger('keydown', { key: 'Escape' })
    expect(wrapper.find('[data-testid="mention-picker"]').exists()).toBe(false)
    await typeInto(wrapper, '@lin')
    expect(wrapper.find('[data-testid="mention-picker"]').exists()).toBe(false)

    await typeInto(wrapper, '@lin @li')
    await vi.advanceTimersByTimeAsync(20)
    await wrapper.find(`[data-testid="mention-option-machine-${M1}"]`).trigger('click')
    await nextTick()
    expect(wrapper.emitted('update:modelValue')!.at(-1)).toEqual([`@lin @[Line 1 press](machine:${M1}) `])

    await wrapper.find('textarea').trigger('keydown', { key: 'Enter', ctrlKey: true })
    expect(wrapper.emitted('submit')).toHaveLength(1)
    wrapper.unmount()
  })

  it('says when the search fails', async () => {
    fetchMock.mockRejectedValueOnce(Object.assign(new Error('400'), { statusCode: 400, data: { message: 'Unknown mention kind' } }))
    const wrapper = mount(MentionTextarea, { props: { modelValue: '', debounceMs: 10 } })
    await typeInto(wrapper, '@zz')
    await vi.advanceTimersByTimeAsync(20)
    expect(wrapper.find('[data-testid="mention-picker"]').text()).toContain('Unknown mention kind')
  })
})

function task(n: number, overrides: Partial<TaskBoardTask> = {}): TaskBoardTask {
  return {
    id: `7b0f3b0e-0000-4000-8000-00000000000${n}`, taskKey: `TASK-00000${n}`, title: `Task ${n}`, description: null, status: 'ToDo', priority: 'Medium', severity: 'Moderate',
    assignee: null, dueAt: null, sortOrder: n, organizationId: 'org-1', createdBy: 'tech', createdAt: '2026-11-14T08:00:00Z',
    updatedAt: '2026-11-14T08:00:00Z', completedAt: null, linkedTickets: [], assigneeUserId: null, blockedBy: [], blocks: [], isBlocked: false,
    mentions: [], unresolvedMentions: [], commentCount: 0, ...overrides
  }
}

describe('mentions on the board and the task page', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  const described = task(1, {
    description: `Swap the bearing of @[Line 1 press](machine:${M1}); ask @[Eve](user:u-eve).`,
    mentions: [{ kind: 'machine', id: M1, label: 'Line 1 press', url: null }],
    unresolvedMentions: [{ kind: 'user', id: 'u-eve', label: 'Eve', token: '@[Eve](user:u-eve)' }]
  })
  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    // useOrganizationNames (organisation names on the task page) keeps its cache in useState.
    vi.stubGlobal('useState', (_key: string, init?: () => unknown) => stateRef(init ? init() : undefined))
    vi.stubGlobal('useHead', vi.fn())
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => store.set(k, v) })
    fetchMock = vi.fn(async (url: string, options?: { method?: string; query?: any; body?: any }) => {
      const method = options?.method ?? 'GET'
      if (url === '/api/v1/tasks' && method === 'GET') return options?.query?.mentions ? [described] : [described, task(2)]
      if (url === '/api/users') return { success: true, users: [] }
      if (/\/comments$/.test(url)) return []
      if (/^\/api\/v1\/tasks\/[^/]+$/.test(url) && method === 'PUT') return { ...described, description: options!.body.description }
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
    return { wrapper, router }
  }

  it('task page: the description shows its mentions as links until "Edit", then saves the edited text', { timeout: 30000 }, async () => {
    const { wrapper } = await mountAt('/dashboard/tasks/TASK-000001', () => import('~/pages/dashboard/tasks/[id].vue'))
    const description = wrapper.find('[data-testid="task-description"]')
    expect(description.find(`[data-mention="machine:${M1}"]`).attributes('href')).toBe(`/dashboard/machines/${M1}`)
    expect(description.find('[data-mention-unresolved]').text()).toBe('@Eve')
    expect(wrapper.find('[data-testid="task-unresolved-mentions"]').text()).toContain('1 mention stays plain text')

    await wrapper.find('[data-testid="task-description-edit"]').trigger('click')
    await wrapper.find('[data-testid="task-description-input"]').setValue('Done by @[Line 1 press](machine:' + M1 + ')')
    await wrapper.find('[data-testid="task-form"]').trigger('submit')
    await flushPromises()
    const put = fetchMock.mock.calls.find(([, o]) => o?.method === 'PUT')!
    expect(put[1].body.description).toBe(`Done by @[Line 1 press](machine:${M1})`)
    expect(wrapper.find('[data-testid="task-description"]').exists()).toBe(true)
  })

  it('board: ?mentions= asks the server for the tasks mentioning the target and can be cleared', async () => {
    const { wrapper, router } = await mountAt(`/dashboard/tasks?mentions=station:${M1.toUpperCase()}`, () => import('~/pages/dashboard/tasks/index.vue'))
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/tasks', { query: { mentions: `machine:${M1}` } })
    expect(wrapper.find('[data-testid="task-filter-mentions"]').text()).toContain('Station Line 1 press')
    expect(wrapper.findAll('[data-testid^="task-card-TASK"]')).toHaveLength(1)
    await wrapper.find('[data-testid="task-filter-mentions-clear"]').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query.mentions).toBeUndefined()
    expect(wrapper.findAll('[data-testid^="task-card-TASK"]')).toHaveLength(2)
  })

  it('board: a malformed mentions filter is an error, not a request', async () => {
    const { wrapper } = await mountAt('/dashboard/tasks?mentions=planet:1', () => import('~/pages/dashboard/tasks/index.vue'))
    expect(fetchMock.mock.calls.some(([url]) => url === '/api/v1/tasks')).toBe(false)
    expect(wrapper.text()).toContain('"planet:1" is not a mention filter')
  })
})

describe('"Mentioned in tasks" on ticket and station pages', () => {
  const TICKET = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee'
  afterEach(() => vi.unstubAllGlobals())

  it('lists the tasks mentioning the object with links, and links the filtered board', async () => {
    const fetchMock = vi.fn(async () => [task(1, { isBlocked: true, assignee: 'Ada' })])
    vi.stubGlobal('$fetch', fetchMock)
    const { default: Panel } = await import('~/components/tasks/MentionedInTasksPanel.vue')
    const wrapper = mount(Panel, { props: { kind: 'ticket', id: TICKET.toUpperCase() }, global: { stubs: { NuxtLink } } })
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/tasks', { query: { mentions: `ticket:${TICKET}`, sort: 'status' } })
    const panel = wrapper.find('[data-testid="mentioned-in-tasks"]')
    expect(panel.text()).toContain('Task 1')
    expect(panel.text()).toContain('Blocked')
    expect(panel.findAll('a').map(a => a.attributes('href'))).toEqual(expect.arrayContaining(['/dashboard/tasks/TASK-000001', `/dashboard/tasks?mentions=ticket%3A${TICKET}`]))
  })

  it('renders nothing for an id that cannot be mentioned, and says when the read fails', async () => {
    const fetchMock = vi.fn(async () => { throw Object.assign(new Error('502'), { statusCode: 502, data: { message: 'The Heimdall backend is currently unavailable.' } }) })
    vi.stubGlobal('$fetch', fetchMock)
    const { default: Panel } = await import('~/components/tasks/MentionedInTasksPanel.vue')
    const local = mount(Panel, { props: { kind: 'ticket', id: 'TKT-local-1' }, global: { stubs: { NuxtLink } } })
    await flushPromises()
    expect(local.find('[data-testid="mentioned-in-tasks"]').exists()).toBe(false)
    expect(fetchMock).not.toHaveBeenCalled()
    const failed = mount(Panel, { props: { kind: 'machine', id: M1 }, global: { stubs: { NuxtLink } } })
    await flushPromises()
    expect(failed.text()).toContain('The Heimdall backend is currently unavailable.')
  })
})
