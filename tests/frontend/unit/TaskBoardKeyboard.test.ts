import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createRouter, createMemoryHistory } from 'vue-router'

/** Task board keyboard (flow review r9 F1): the create form takes the focus, Escape closes it, the focus returns. */
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))
vi.mock('~/services/maintenance', () => ({ getMaintenanceService: () => ({ subscribeToEvents: () => () => {} }) }))
const NuxtLink = { props: ['to'], template: '<a :href="typeof to === \'string\' ? to : \'#\'"><slot /></a>' }

describe('task board: create form keyboard (F1)', () => {
  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => store.set(k, v) })
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
      if (url === '/api/v1/tasks') return []
      if (url === '/api/users') return { success: true, users: [] }
      throw new Error(`unexpected ${url}`)
    }))
  })
  afterEach(() => vi.unstubAllGlobals())

  it('focuses the title when "New task" opens the form, closes it on Escape and returns the focus', { timeout: 30000 }, async () => {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] })
    await router.push('/dashboard/tasks')
    const page = (await import('~/pages/dashboard/tasks/index.vue')).default
    const wrapper = mount(page, { attachTo: document.body, global: { plugins: [router], stubs: { NuxtLink } } })
    await flushPromises()

    const button = wrapper.find('[data-testid="task-board-new"]')
    await button.trigger('click')
    await flushPromises()
    expect(document.activeElement?.id).toBe('task-create-title')
    expect(button.attributes('aria-expanded')).toBe('true')

    await wrapper.find('[data-testid="task-create-title"]').trigger('keydown', { key: 'Escape' })
    await flushPromises()
    expect(wrapper.find('[data-testid="task-board-create"]').exists()).toBe(false)
    expect(document.activeElement?.id).toBe('task-board-new')
    wrapper.unmount()
  })
})

describe('ticket list rows (F2)', () => {
  it('reach each row with a named link that opens the ticket like the row, and name the chevron', async () => {
    const { default: TicketList } = await import('~/components/tickets/TicketList.vue')
    const ticket = {
      id: 't-1', organizationId: 'org-a', ticketNumber: 'TKT-000083', title: 'Resin flow drifting', stationId: 'st', stationName: 'Resin cell', description: '', status: 'Open',
      priority: 'High', createdAt: '2026-11-26T08:00:00Z', updatedAt: '2026-11-26T08:00:00Z', comments: [], attachments: []
    }
    const wrapper = mount(TicketList, { props: { tickets: [ticket as any] }, global: { stubs: { NuxtLink } } })
    await flushPromises()
    const link = wrapper.find('[data-testid="ticket-row-link"]')
    expect(link.attributes('href')).toBe('/dashboard/tickets/t-1')
    expect(link.attributes('aria-label')).toBe('Open TKT-000083: Resin flow drifting')
    await link.trigger('click')
    expect(wrapper.emitted('selectTicket')).toHaveLength(1)
    // A Ctrl+click keeps the browser's new-tab behaviour.
    await link.trigger('click', { ctrlKey: true })
    expect(wrapper.emitted('selectTicket')).toHaveLength(1)
    const chevron = wrapper.find('button[aria-label="Open TKT-000083"]')
    expect(chevron.exists()).toBe(true)
    await chevron.trigger('click')
    // Once, not twice (the row's own click no longer fires as well).
    expect(wrapper.emitted('selectTicket')).toHaveLength(2)
  })
})
