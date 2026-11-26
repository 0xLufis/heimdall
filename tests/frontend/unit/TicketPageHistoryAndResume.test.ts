import { describe, it, expect, vi, beforeEach, beforeAll } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref, nextTick } from 'vue'
import { mergeListRowIntoTicket, ticketTimeline } from '~/utils/ticketHistory'
import type { MaintenanceTicket } from '~/types/maintenance'

/**
 * Ticket page (ui-review r10): the timeline keeps the server's change history when the shared ticket list reloads
 * (the list rows have none: the status changes vanished after a reload); Resume keeps the assignee of a ticket that
 * was handed over while Pending; a resolution needs a note.
 */
describe('mergeListRowIntoTicket', () => {
  const ticket = {
    id: 't1', status: 'Pending', assignedTechnicianName: 'Otto', startedAt: '2026-11-26T08:10:00Z',
    changeHistory: [{ id: 'a' }, { id: 'b' }], comments: [{ id: 'c1' }], attachments: []
  }

  it('takes the live fields of the row and keeps what the row does not carry', () => {
    const merged = mergeListRowIntoTicket(ticket, { status: 'InProgress', startedAt: undefined, changeHistory: undefined, comments: [] } as any)
    expect(merged.status).toBe('InProgress')
    expect(merged.startedAt).toBe('2026-11-26T08:10:00Z')
    expect(merged.changeHistory).toHaveLength(2)
    expect(merged.comments).toHaveLength(1)
  })

  it('takes a longer history from the row', () => {
    const merged = mergeListRowIntoTicket(ticket, { changeHistory: [{ id: 'a' }, { id: 'b' }, { id: 'c' }] } as any)
    expect(merged.changeHistory).toHaveLength(3)
  })
})

describe('pending reason in the timeline', () => {
  const history = [
    { id: 'a', timestamp: '2026-11-26T08:05:00Z', field: 'status', oldValue: 'InProgress', newValue: 'Pending', note: 'Status changed' },
    { id: 'b', timestamp: '2026-11-26T08:10:00Z', field: 'status', oldValue: 'Pending', newValue: 'InProgress', note: 'Status changed' },
    { id: 'c', timestamp: '2026-11-26T08:20:00Z', field: 'status', oldValue: 'InProgress', newValue: 'Pending', note: 'Status changed' }
  ]
  it('shows the current hold reason on the change that started it only', () => {
    const events = ticketTimeline({ createdAt: '2026-11-26T08:00:00Z', status: 'Pending', pendingReason: 'Custom', pendingDetails: 'night shift', changeHistory: history })
      .filter(e => e.kind === 'event') as Array<{ id: string, detail: string | null }>
    expect(events.find(e => e.id === 'change-c')!.detail).toBe('Custom: night shift')
    expect(events.find(e => e.id === 'change-a')!.detail).toBeNull()
  })
  it('shows no reason once the ticket left Pending', () => {
    const events = ticketTimeline({ createdAt: '2026-11-26T08:00:00Z', status: 'Closed', pendingReason: 'Custom', pendingDetails: 'night shift', changeHistory: history })
      .filter(e => e.kind === 'event') as Array<{ detail: string | null }>
    expect(events.every(e => e.detail === null)).toBe(true)
  })
})

vi.mock('vue-router', () => ({ useRoute: () => ({ params: { id: 't1' }, path: '/dashboard/tickets/t1', query: {} }), useRouter: () => ({ push: vi.fn(), replace: vi.fn() }) }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))
vi.mock('~/utils/auth-client', () => ({ authClient: { useSession: () => ref({ data: { user: { name: 'Ada Ampere' } } }), useActiveOrganization: () => ref({ data: null }) } }))
vi.mock('~/composables/usePageBreadcrumb', () => ({ usePageBreadcrumb: vi.fn() }))

const tickets = ref<MaintenanceTicket[]>([])
const updateStatus = vi.fn(async () => ({}))
vi.mock('~/composables/useMaintenance', () => ({
  useMaintenance: () => ({ tickets, updateStatus, setPending: vi.fn(), reserveTicket: vi.fn(), qrPickup: vi.fn() })
}))

const serverTicket = (): MaintenanceTicket => ({
  id: 't1', organizationId: 'org-a', ticketNumber: 'TKT-000086', stationId: 'st', stationName: 'NV-L1-OP030', title: 'Resin bead', description: 'd',
  status: 'Pending', priority: 'Medium', assignedTechnicianName: 'Otto Ohm', createdAt: '2026-11-26T08:00:00Z', updatedAt: '2026-11-26T09:00:00Z',
  comments: [], attachments: [],
  changeHistory: [
    { id: 'h1', timestamp: '2026-11-26T08:05:00Z', changedBy: 'Ada Ampere', field: 'status', oldValue: 'Open', newValue: 'InProgress', note: 'Status changed' },
    { id: 'h2', timestamp: '2026-11-26T08:30:00Z', changedBy: 'Ada Ampere', field: 'status', oldValue: 'InProgress', newValue: 'Pending', note: 'Status changed' },
    { id: 'h3', timestamp: '2026-11-26T08:40:00Z', changedBy: 'Ada Ampere', field: 'assignedTo', oldValue: 'Ada Ampere', newValue: 'Otto Ohm', note: 'Handed over' }
  ]
} as unknown as MaintenanceTicket)

describe('ticket page: history after a list reload, Resume, Resolve', () => {
  beforeEach(() => {
    updateStatus.mockClear()
    tickets.value = []
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
      if (String(url) === '/api/tickets/t1') return { ticket: serverTicket() }
      return {}
    }))
  })

  let Page: any
  beforeAll(async () => { Page = (await import('~/pages/dashboard/tickets/[id].vue')).default }, 60_000)

  const mountPage = async () => {
    const wrapper = mount(Page, {
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' },
          ClientOnly: { template: '<div><slot /></div>' },
          TicketEscalationPanel: true, DynamicUiExtensions: true, TicketServiceLog: true, TicketErrorDefinitionCard: true,
          TicketLinkedTasksPanel: true, MentionedInTasksPanel: true, SkeletonPanes: true, MentionTextarea: true,
          SearchableTargetCombobox: true
        }
      }
    })
    await flushPromises()
    return wrapper
  }

  const timelineText = (wrapper: any) => wrapper.find('[data-testid="ticket-timeline"]').text()

  it('keeps the status changes and the hand-over when the list replaces its row', async () => {
    const wrapper = await mountPage()
    expect(timelineText(wrapper)).toContain('Status In progress → Pending')
    // A list reload (fetchTickets) puts a normalised row without changeHistory in the shared list.
    const { changeHistory: _dropped, ...row } = serverTicket() as any
    tickets.value = [{ ...row, comments: [], attachments: [] }]
    await nextTick()
    await flushPromises()
    expect(timelineText(wrapper)).toContain('Status Open → In progress')
    expect(timelineText(wrapper)).toContain('Changed assignee: Ada Ampere → Otto Ohm')
  })

  it('Resume keeps the assignee; taking over is a separate action', async () => {
    const wrapper = await mountPage()
    await wrapper.find('[data-testid="ticket-resume-button"]').trigger('click')
    await flushPromises()
    expect(updateStatus).toHaveBeenCalledWith('t1', 'InProgress', undefined)
    await wrapper.find('[data-testid="ticket-takeover-resume-button"]').trigger('click')
    await flushPromises()
    expect(updateStatus).toHaveBeenLastCalledWith('t1', 'InProgress', 'Ada Ampere')
  })

  it('Confirm Resolution stays disabled until the note has text', async () => {
    const wrapper = await mountPage()
    const resolve = wrapper.findAll('button').find((b: any) => b.text().includes('Resolve Incident'))!
    await resolve.trigger('click')
    const confirm = wrapper.find('[data-testid="ticket-confirm-resolve"]')
    expect(confirm.attributes('disabled')).toBeDefined()
    await wrapper.find('#ticket-resolution-note').setValue('   ')
    expect(wrapper.find('[data-testid="ticket-confirm-resolve"]').attributes('disabled')).toBeDefined()
    await wrapper.find('#ticket-resolution-note').setValue('Replaced the nozzle')
    expect(wrapper.find('[data-testid="ticket-confirm-resolve"]').attributes('disabled')).toBeUndefined()
  })
})
