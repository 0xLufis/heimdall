import { describe, it, expect, vi, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { organizationIdOf, rowChangeRefusal, sharedRowReadOnlyReason } from '~/utils/tenantRows'

/**
 * The global-row rule in the UI (security review r9 A-5, B-1, B-3): shared (organisation-less) plant-data rows are
 * read-only for organisation users; the pages hide their write controls with the reason (`rowChangeRefusal`).
 */
describe('rowChangeRefusal', () => {
  it('refuses a shared row to an organisation user, with the reason naming the kind', () => {
    expect(rowChangeRefusal({ organizationId: null }, false, 'ticket')).toBe(sharedRowReadOnlyReason('ticket'))
    expect(rowChangeRefusal({ organizationId: '' }, false, 'part')).toContain('Shared part (no organisation)')
    // Legacy stand-ins and a missing field count as shared: an incomplete row fails closed.
    expect(rowChangeRefusal({ organizationId: 'Heimdall Root' }, false, 'client PC')).toContain('Shared client PC')
    expect(rowChangeRefusal({}, false, 'station')).toContain('Shared station')
  })

  it('lets plant-wide viewers change shared rows and everyone change their organisation\'s rows', () => {
    expect(rowChangeRefusal({ organizationId: null }, true, 'ticket')).toBeNull()
    expect(rowChangeRefusal({ organizationId: 'org-a' }, false, 'ticket')).toBeNull()
    expect(rowChangeRefusal(null, false, 'ticket')).toBeNull()
  })
})

describe('organizationIdOf (ticket mappers keep the organisation)', () => {
  it('reads camel or PascalCase, keeps null, and adds nothing when the field is missing', () => {
    expect(organizationIdOf({ organizationId: 'org-a' })).toEqual({ organizationId: 'org-a' })
    expect(organizationIdOf({ OrganizationId: null })).toEqual({ organizationId: null })
    expect(organizationIdOf({ id: 'x' })).toEqual({})
    expect(organizationIdOf(null)).toEqual({})
  })
})

const role = vi.hoisted(() => ({ value: 'technician' }))
vi.mock('~/composables/useAuthSession', async () => {
  const { computed } = await import('vue')
  return { useAuthSession: () => ({ userRole: computed(() => role.value) }) }
})

describe('ticket views hide the write controls of a shared ticket', () => {
  afterEach(() => { vi.unstubAllGlobals(); role.value = 'technician' })
  const ticket = (organizationId: string | null) => ({
    id: '0c1d0000-0000-4000-8000-000000000001', ticketNumber: 'TKT-000001', stationId: '', title: 'Feeder jam', description: '',
    status: 'Open', priority: 'High', organizationId, createdAt: '2026-11-20T08:00:00Z', updatedAt: '2026-11-20T08:00:00Z', comments: [], attachments: [], tags: ['a']
  })
  const stubFetch = () => vi.stubGlobal('$fetch', vi.fn(async (url: string) => (String(url).includes('/task-links')
    ? { ticketId: 'x', ticketStatus: 'Open', canClose: true, closureBlockedReason: null, links: [] }
    : [])))

  it('drawer: notice, no status, pickup, edit, tag, upload or comment controls', async () => {
    stubFetch()
    const { default: TicketDetailDrawer } = await import('~/components/tickets/TicketDetailDrawer.vue')
    const shared = mount(TicketDetailDrawer, { props: { ticket: ticket(null) as any, open: true } })
    await flushPromises()
    expect(shared.find('[data-testid="read-only-notice"]').text()).toContain('Shared ticket (no organisation)')
    for (const text of ['Scan & Pickup Ticket', 'Reassign Equipment', 'Edit / Fix Typos', 'Add Images']) expect(shared.text()).not.toContain(text)
    expect(shared.find('input[placeholder="Add technician observation or note..."]').exists()).toBe(false)

    const own = mount(TicketDetailDrawer, { props: { ticket: ticket('org-a') as any, open: true } })
    await flushPromises()
    expect(own.find('[data-testid="read-only-notice"]').exists()).toBe(false)
    expect(own.text()).toContain('Scan & Pickup Ticket')

    role.value = 'system_admin'
    const admin = mount(TicketDetailDrawer, { props: { ticket: ticket(null) as any, open: true } })
    await flushPromises()
    expect(admin.find('[data-testid="read-only-notice"]').exists()).toBe(false)
  })

  it('workbench: no investigation actions and no note box', async () => {
    stubFetch()
    const { default: TicketDetailWorkbench } = await import('~/components/tickets/TicketDetailWorkbench.vue')
    const shared = mount(TicketDetailWorkbench, { props: { ticket: ticket(null) as any }, global: { stubs: { NuxtLink: { template: '<a><slot /></a>' } } } })
    await flushPromises()
    expect(shared.find('[data-testid="read-only-notice"]').exists()).toBe(true)
    expect(shared.find('[data-testid="workbench-actions"]').exists()).toBe(false)
    const own = mount(TicketDetailWorkbench, { props: { ticket: ticket('org-a') as any }, global: { stubs: { NuxtLink: { template: '<a><slot /></a>' } } } })
    await flushPromises()
    expect(own.find('[data-testid="workbench-actions"]').exists()).toBe(true)
  })

  it('kanban: a shared card is not draggable and offers no quick actions', async () => {
    stubFetch()
    const { default: TicketKanbanBoard } = await import('~/components/tickets/TicketKanbanBoard.vue')
    const board = mount(TicketKanbanBoard, { props: { tickets: [{ ...ticket(null), id: 's-1' }, { ...ticket('org-a'), id: 'o-1', ticketNumber: 'TKT-000002' }] as any } })
    await flushPromises()
    const cards = board.findAll('[data-testid="kanban-card"]')
    expect(cards).toHaveLength(2)
    const shared = cards.find(c => c.text().includes('TKT-000001'))!
    const own = cards.find(c => c.text().includes('TKT-000002'))!
    expect(shared.attributes('draggable')).toBe('false')
    expect(shared.attributes('title')).toContain('Shared ticket')
    expect(shared.find('[data-testid="kanban-card-actions"]').exists()).toBe(false)
    expect(own.attributes('draggable')).toBe('true')
    expect(own.find('[data-testid="kanban-card-actions"]').exists()).toBe(true)
  })
})
