import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { reactive, ref, nextTick } from 'vue'
import TicketKanbanBoard from '~/components/tickets/TicketKanbanBoard.vue'
import TagFilterBar from '~/components/tickets/TagFilterBar.vue'
import { parseTicketsViewState, ticketsViewQuery, sameQuery } from '~/utils/ticketsViewState'
import { newTicketLocation } from '~/utils/deepLinkQueries'
import { ticketSlaCountdown } from '~/utils/ticketSla'
import type { MaintenanceTicket } from '~/types/maintenance'

/**
 * Tickets page flows from the r9 flow review: the view in the URL (E3), the list first (E2), "Report Incident" on
 * the filtered station (E1), the side panel from the kanban board with Escape and focus return (E4, F2), kanban text
 * search and SLA (E5), the tag filter without `#` (E5) and a confirmed de-escalation (D5).
 */
const NOW = Date.parse('2026-11-26T12:00:00Z')
const ticket = (id: string, over: Partial<MaintenanceTicket> = {}): MaintenanceTicket => ({
  id, organizationId: 'org-a', ticketNumber: `TKT-${id}`, stationId: 'st-1', stationName: 'Resin cell', title: `Ticket ${id}`, description: '',
  status: 'Open', priority: 'High', createdAt: '2026-11-20T08:00:00Z', updatedAt: '2026-11-20T08:00:00Z', comments: [], attachments: [], tags: [],
  ...over
} as MaintenanceTicket)
const stubs = { NuxtLink: { template: '<a><slot /></a>' } }

describe('tickets view state in the URL (E3)', () => {
  it('reads view, search, tags, metric and split, ignoring unknown values', () => {
    expect(parseTicketsViewState({ view: 'kanban', q: 'uirev2', tag: ['#a', '#b'], metric: 'overdue', split: '1' }))
      .toEqual({ view: 'kanban', search: 'uirev2', tags: ['#a', '#b'], metric: 'overdue', split: true })
    expect(parseTicketsViewState({ view: 'grid', metric: 'nope', tag: '#a' }))
      .toEqual({ view: 'list', search: '', tags: ['#a'], metric: null, split: false })
  })

  it('writes its own keys, leaves defaults out and keeps the deep-link keys', () => {
    const q = ticketsViewQuery({ view: 'kanban', search: 'nozzle', tags: ['#uirev2'], metric: null, split: false }, { stationId: 'st-1', view: 'list', ticketId: 't1' })
    expect(q).toEqual({ stationId: 'st-1', ticketId: 't1', view: 'kanban', q: 'nozzle', tag: '#uirev2' })
    expect(ticketsViewQuery({ view: 'list', search: ' ', tags: [], metric: null, split: false }, { view: 'kanban', q: 'x' })).toEqual({})
    expect(sameQuery({ tag: '#a' }, { tag: ['#a'] })).toBe(true)
    expect(sameQuery({ a: '1' }, { a: '1', b: '2' })).toBe(false)
  })
})

describe('Report Incident from a station-filtered list (E1)', () => {
  const stations = [{ id: 'de30de30-0000-4000-8000-000000000030', customIdentifier: 'NV-L1-OP030', name: 'OP030', displayName: 'Trickle Resin Dispensing Cell' }]

  it('starts the new ticket on the station the list is narrowed to', () => {
    expect(newTicketLocation({ stationId: 'NV-L1-OP030', handle: '' }, stations)).toEqual({
      path: '/dashboard/tickets/new',
      query: { stationId: 'de30de30-0000-4000-8000-000000000030', stationName: 'Trickle Resin Dispensing Cell' }
    })
    expect(newTicketLocation({ stationId: 'unknown-st', handle: '' }, stations)).toEqual({ path: '/dashboard/tickets/new', query: { stationId: 'unknown-st' } })
    expect(newTicketLocation({ stationId: '', handle: '' }, stations)).toEqual({ path: '/dashboard/tickets/new' })
    // A floor-plan handle alone is no station id: no prefill unless the directory resolves it.
    expect(newTicketLocation({ stationId: '', handle: 'CAD-7' }, stations)).toEqual({ path: '/dashboard/tickets/new' })
  })
})

describe('kanban board (E5, D5)', () => {
  beforeEach(() => { vi.useFakeTimers({ now: NOW, toFake: ['Date'] }) })

  it('shows the SLA countdown of open tickets only', () => {
    expect(ticketSlaCountdown({ slaDueAt: '2026-11-27T11:00:00Z', status: 'Open' }, NOW)).toEqual({ text: 'SLA due in 23 h', overdue: false })
    expect(ticketSlaCountdown({ slaDueAt: '2026-11-23T19:00:00Z', status: 'InProgress' }, NOW)).toEqual({ text: 'SLA overdue 2 d 17 h', overdue: true })
    expect(ticketSlaCountdown({ slaDueAt: '2026-11-23T19:00:00Z', status: 'Resolved' }, NOW)).toBeNull()
    expect(ticketSlaCountdown({ slaDueAt: null, status: 'Open' }, NOW)).toBeNull()

    const wrapper = mount(TicketKanbanBoard, {
      props: { tickets: [ticket('a', { slaDueAt: '2026-11-23T19:00:00Z' }), ticket('b')] },
      global: { stubs }
    })
    const sla = wrapper.findAll('[data-testid="kanban-sla"]')
    expect(sla).toHaveLength(1)
    expect(sla[0]!.text()).toBe('SLA overdue 2 d 17 h')
    vi.useRealTimers()
  })

  it('filters the cards by text and reports the search to the page', async () => {
    const wrapper = mount(TicketKanbanBoard, {
      props: { tickets: [ticket('a', { title: 'uirev2 Resin flow drifting' }), ticket('b', { title: 'Ring light flicker' })], search: '' },
      global: { stubs }
    })
    expect(wrapper.findAll('[data-testid="kanban-card"]')).toHaveLength(2)
    await wrapper.find('[data-testid="kanban-search"]').setValue('uirev2')
    expect(wrapper.emitted('update:search')!.at(-1)).toEqual(['uirev2'])
    await wrapper.setProps({ search: 'uirev2' })
    const cards = wrapper.findAll('[data-testid="kanban-card"]')
    expect(cards).toHaveLength(1)
    expect(cards[0]!.text()).toContain('uirev2 Resin flow drifting')
    vi.useRealTimers()
  })

  it('opens a card with Enter (the page shows it in the side panel)', async () => {
    const wrapper = mount(TicketKanbanBoard, { props: { tickets: [ticket('a')] }, global: { stubs } })
    const card = wrapper.find('[data-testid="kanban-card"]')
    expect(card.attributes('tabindex')).toBe('0')
    expect(card.attributes('aria-label')).toBe('TKT-a: Ticket a')
    await card.trigger('keydown', { key: 'Enter' })
    expect(wrapper.emitted('selectTicket')![0]![0]).toMatchObject({ id: 'a' })
    vi.useRealTimers()
  })

  it('asks before de-escalating and only then ends the escalation', async () => {
    const t = ticket('esc', { isEscalated: true, escalationLevel: 2, escalationTarget: 'Engineering' })
    const wrapper = mount(TicketKanbanBoard, { props: { tickets: [t] }, global: { stubs }, attachTo: document.body })
    const button = wrapper.find('[data-testid="kanban-deescalate"]')
    expect(button.text()).toBe('De-escalate')
    await button.trigger('click')
    await flushPromises()
    expect(wrapper.emitted('resolveEscalation')).toBeFalsy()
    expect(t.isEscalated).toBe(true)
    const confirm = document.body.querySelector<HTMLButtonElement>('[data-testid="confirm-action"]')
    expect(confirm).not.toBeNull()
    expect(document.body.textContent).toContain('De-escalate TKT-esc?')
    confirm!.click()
    await flushPromises()
    expect(wrapper.emitted('resolveEscalation')).toEqual([['esc']])
    wrapper.unmount()
    vi.useRealTimers()
  })
})

describe('tag filter (E5)', () => {
  it('finds a tag with or without its leading #', async () => {
    const wrapper = mount(TagFilterBar, { props: { availableTags: ['#uirev2', '#Laser', 'NV-L1-OP030'], selectedTags: [] } })
    const input = wrapper.find('input')
    await input.setValue('uirev2')
    expect(wrapper.findAll('button[aria-pressed]').map(b => b.text())).toEqual(['#uirev2'])
    await input.setValue('#laser')
    expect(wrapper.findAll('button[aria-pressed]').map(b => b.text())).toEqual(['#Laser'])
    expect(wrapper.text()).not.toContain('No tags match')
  })
})

// ── The page: URL state, list first, side panel ─────────────────────────────
const routeState = reactive<{ path: string; query: Record<string, any> }>({ path: '/dashboard/tickets', query: {} })
const replace = vi.fn((to: any) => {
  if (typeof to === 'string') { routeState.path = to; routeState.query = {}; return }
  routeState.query = { ...(to.query ?? {}) }
})
const push = vi.fn()
vi.mock('vue-router', () => ({ useRoute: () => routeState, useRouter: () => ({ replace, push }) }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))
vi.mock('~/utils/auth-client', () => ({ authClient: { useSession: () => ref(null), useActiveOrganization: () => ref({ data: null }) } }))

const pageTickets = ref<MaintenanceTicket[]>([])
const selectedTicket = ref<MaintenanceTicket | null>(null)
const pageUpdateStatus = vi.fn(async () => ({}))
vi.mock('~/composables/useMaintenance', () => ({
  useMaintenance: () => ({
    tickets: pageTickets,
    metrics: ref({ totalTickets: 2, openCount: 2, inProgressCount: 0, pendingCount: 0, resolvedCount: 0, closedCount: 0, escalatedCount: 0, criticalCount: 0, overdueCount: 0, slaCompliancePercent: 97 }),
    selectedTicket,
    isLoading: ref(false),
    pendingOfflineCount: ref(0),
    loadError: ref(''),
    fetchTickets: vi.fn(async () => {}),
    updateStatus: pageUpdateStatus, setPending: vi.fn(), escalateTicket: vi.fn(), resolveEscalation: vi.fn(), reserveTicket: vi.fn(), qrPickup: vi.fn()
  })
}))
vi.mock('~/composables/useStations', () => ({ useStations: () => ({ stations: ref([]), fetchStations: vi.fn() }) }))

describe('tickets page (E2, E3, E4, F2)', () => {
  const ListStub = { name: 'TicketList', props: ['tickets', 'search'], emits: ['selectTicket', 'update:search'], template: '<div data-testid="list-stub"><button v-for="t in tickets" :key="t.id" :data-open="t.id" @click="$emit(\'selectTicket\', t)">{{ t.ticketNumber }}</button></div>' }
  const KanbanStub = { name: 'TicketKanbanBoard', props: ['tickets', 'search'], emits: ['selectTicket', 'update:search', 'moveStatus'], template: '<div data-testid="kanban-stub"><button v-for="t in tickets" :key="t.id" :data-open="t.id" @click="$emit(\'selectTicket\', t)">{{ t.ticketNumber }}</button></div>' }
  const WorkbenchStub = {
    name: 'TicketDetailWorkbench',
    props: ['ticket'],
    emits: ['close', 'updated'],
    setup(_: unknown, { expose }: any) {
      const el = ref<HTMLElement | null>(null)
      expose({ focus: () => el.value?.focus() })
      return { el }
    },
    template: '<div ref="el" tabindex="-1" data-testid="workbench-stub" @keydown.esc="$emit(\'close\')">{{ ticket.ticketNumber }}</div>'
  }

  const mountPage = async (query: Record<string, any> = {}) => {
    routeState.path = '/dashboard/tickets'
    routeState.query = { ...query }
    pageTickets.value = [ticket('a'), ticket('b')]
    selectedTicket.value = null
    vi.stubGlobal('definePageMeta', vi.fn())
    const Page = (await import('~/pages/dashboard/tickets/index.vue')).default
    const wrapper = mount(Page, {
      attachTo: document.body,
      global: {
        stubs: {
          ...stubs,
          TicketList: ListStub,
          TicketKanbanBoard: KanbanStub,
          TicketDetailWorkbench: WorkbenchStub,
          TicketPersonalHeader: true,
          LineStopAlarmBanner: true,
          TicketMetricsOverview: { template: '<div data-testid="metric-tiles" />' },
          TicketResolvedLog: true,
          MachineQrModal: true,
          QrScanner: true,
          TicketResolveDialog: { name: 'TicketResolveDialog', props: ['open', 'ticket'], template: '<div v-if="open" data-testid="resolve-dialog-stub">{{ ticket?.ticketNumber }}</div>' }
        },
        directives: { ctx: {} }
      }
    })
    await flushPromises()
    return wrapper
  }

  beforeEach(() => {
    replace.mockClear(); push.mockClear()
    try { localStorage.clear() } catch { /* jsdom */ }
  })

  it('starts with the summary collapsed to one line and remembers when it is opened', async () => {
    const wrapper = await mountPage()
    expect(wrapper.find('[data-testid="tickets-summary"]').text()).toContain('2 open')
    expect(wrapper.find('[data-testid="metric-tiles"]').exists()).toBe(false)
    await wrapper.find('[data-testid="tickets-summary-toggle"]').trigger('click')
    expect(wrapper.find('[data-testid="metric-tiles"]').exists()).toBe(true)
    expect(localStorage.getItem('heimdall.tickets.summaryOpen')).toBe('1')
    wrapper.unmount()
  })

  it('restores the kanban view and search from the URL and writes changes back with replace', async () => {
    const wrapper = await mountPage({ view: 'kanban', q: 'resin' })
    const kanban = wrapper.findComponent({ name: 'TicketKanbanBoard' })
    expect(kanban.exists()).toBe(true)
    expect(kanban.props('search')).toBe('resin')
    kanban.vm.$emit('update:search', 'nozzle')
    await flushPromises()
    expect(routeState.query).toMatchObject({ view: 'kanban', q: 'nozzle' })
    expect(push).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('opens a kanban card in the side panel (not the ticket page), focuses it, closes it with Escape and returns the focus', async () => {
    const wrapper = await mountPage({ view: 'kanban' })
    const opener = wrapper.find<HTMLButtonElement>('[data-open="a"]')
    opener.element.focus()
    await opener.trigger('click')
    await flushPromises()
    expect(push).not.toHaveBeenCalled()
    const panel = wrapper.find('[data-testid="workbench-stub"]')
    expect(panel.text()).toBe('TKT-a')
    expect(routeState.query.ticketId).toBe('a')
    expect(document.activeElement).toBe(panel.element)

    await panel.trigger('keydown', { key: 'Escape' })
    await flushPromises()
    expect(wrapper.find('[data-testid="workbench-stub"]').exists()).toBe(false)
    expect(routeState.query.ticketId).toBeUndefined()
    expect(document.activeElement).toBe(wrapper.find('[data-open="a"]').element)
    wrapper.unmount()
  })

  it('a kanban move to Resolved opens the closing-note dialog; other moves change the status', async () => {
    pageUpdateStatus.mockClear()
    const wrapper = await mountPage({ view: 'kanban' })
    const kanban = wrapper.findComponent({ name: 'TicketKanbanBoard' })
    kanban.vm.$emit('moveStatus', 'a', 'Resolved')
    await flushPromises()
    expect(wrapper.find('[data-testid="resolve-dialog-stub"]').text()).toBe('TKT-a')
    expect(pageUpdateStatus).not.toHaveBeenCalled()
    kanban.vm.$emit('moveStatus', 'b', 'InProgress')
    await flushPromises()
    expect(pageUpdateStatus).toHaveBeenCalledWith('b', 'InProgress')
    wrapper.unmount()
  })

  it('the list without Split still opens the full ticket page', async () => {
    const wrapper = await mountPage()
    await wrapper.find('[data-open="b"]').trigger('click')
    expect(push).toHaveBeenCalledWith('/dashboard/tickets/b')
    wrapper.unmount()
  })

  it('reopens the panel from ?ticketId= in split mode after a reload', async () => {
    const wrapper = await mountPage({ split: '1', ticketId: 'b' })
    await nextTick()
    expect(wrapper.find('[data-testid="workbench-stub"]').text()).toBe('TKT-b')
    expect(wrapper.find('[data-testid="tickets-split-toggle"]').attributes('aria-pressed')).toBe('true')
    wrapper.unmount()
  })
})

describe('critical banner label (B8)', () => {
  it('names what it counts: open critical or escalated tickets, not line stops', async () => {
    const { default: LineStopAlarmBanner } = await import('~/components/tickets/LineStopAlarmBanner.vue')
    const wrapper = mount(LineStopAlarmBanner, { props: { tickets: [ticket('x', { priority: 'Critical', isLineStop: false })] } })
    expect(wrapper.find('[data-testid="critical-banner-title"]').text()).toBe('Critical or escalated incidents open')
    expect(wrapper.text()).not.toContain('Line-Stop')
  })
})
