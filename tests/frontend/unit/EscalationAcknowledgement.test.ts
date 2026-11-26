import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'

vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))

import { escalationAcknowledgementFields } from '~/utils/backendTicketFields'
import { acknowledgementText, type TicketEscalationState } from '~/utils/escalationMatrix'
import { ticketTimeline } from '~/utils/ticketHistory'
import { mapBackendTicketToStore } from '~~/server/utils/ticketsStore'
import EscalationLevelChip from '~/components/escalations/EscalationLevelChip.vue'
import TicketEscalationPanel from '~/components/escalations/TicketEscalationPanel.vue'
import TicketKanbanBoard from '~/components/tickets/TicketKanbanBoard.vue'
import type { MaintenanceTicket } from '~/types/maintenance'

/**
 * Acknowledging an escalation in the web app: the ticket fields from the backend, the "Acknowledged by X, 5 min ago"
 * text, the level chip of the board and the list (filled = unacknowledged, outlined = acknowledged), the panel's
 * Acknowledge action and the timeline entry.
 */
const NOW = Date.parse('2026-11-26T10:00:00Z')
const minutesAgo = (m: number) => new Date(NOW - m * 60_000).toISOString()

describe('acknowledgement fields', () => {
  it('reads the backend fields and its verdict, and derives it for an older payload', () => {
    expect(escalationAcknowledgementFields({ isEscalated: true, escalationLevel: 2, escalationAcknowledgedLevel: 2, escalationAcknowledgedBy: 'Anna', escalationAcknowledgedAt: minutesAgo(5), escalationAcknowledged: true }))
      .toEqual({ escalationAcknowledgedLevel: 2, escalationAcknowledgedBy: 'Anna', escalationAcknowledgedAt: minutesAgo(5), escalationAcknowledged: true })
    // A higher level reached since (the backend clears the fields, but an older row may still carry them).
    expect(escalationAcknowledgementFields({ IsEscalated: true, EscalationLevel: 3, EscalationAcknowledgedLevel: 2, EscalationAcknowledgedAt: minutesAgo(5) }).escalationAcknowledged).toBe(false)
    expect(escalationAcknowledgementFields({ isEscalated: true, escalationLevel: 2, escalationAcknowledgedLevel: 2, escalationAcknowledgedAt: minutesAgo(5) }).escalationAcknowledged).toBe(true)
    expect(escalationAcknowledgementFields({}).escalationAcknowledged).toBe(false)
  })

  it('reaches the BFF ticket cache', () => {
    const mapped = mapBackendTicketToStore({ id: 't1', title: 'x', isEscalated: true, escalationLevel: 1, escalationAcknowledgedLevel: 1, escalationAcknowledgedBy: 'Bela', escalationAcknowledgedAt: minutesAgo(1), escalationAcknowledged: true })
    expect([mapped.escalationAcknowledged, mapped.escalationAcknowledgedBy]).toEqual([true, 'Bela'])
  })

  it('words who acknowledged and how long ago', () => {
    expect(acknowledgementText('Anna Kovács', minutesAgo(5), NOW)).toBe('Acknowledged by Anna Kovács, 5 min ago')
    expect(acknowledgementText('Anna', new Date(NOW - 20_000).toISOString(), NOW)).toBe('Acknowledged by Anna, just now')
    expect(acknowledgementText(null, minutesAgo(90), NOW)).toBe('Acknowledged, 1 h 30 min ago')
    expect(acknowledgementText('Anna', null, NOW)).toBe('')
  })
})

describe('EscalationLevelChip', () => {
  it('is filled while unacknowledged and outlined with who acknowledged it afterwards', () => {
    const open = mount(EscalationLevelChip, { props: { level: 2, isEscalated: true, acknowledged: false } })
    expect(open.attributes('data-acknowledged')).toBe('false')
    expect(open.classes()).toContain('bg-rose-600')
    expect(open.attributes('title')).toBe('Escalation not acknowledged yet')

    const seen = mount(EscalationLevelChip, { props: { level: 2, isEscalated: true, acknowledged: true, acknowledgedBy: 'Anna', acknowledgedAt: new Date().toISOString() } })
    expect(seen.attributes('data-acknowledged')).toBe('true')
    expect(seen.classes()).not.toContain('bg-rose-600')
    expect(seen.text()).toContain('L2')
    expect(seen.attributes('title')).toContain('Acknowledged by Anna')
    expect(mount(EscalationLevelChip, { props: { level: 2, isEscalated: false } }).html()).not.toContain('L2')
  })

  it('marks the kanban cards', () => {
    const card = (id: string, acknowledged: boolean) => ({
      id, organizationId: 'org-a', ticketNumber: `TKT-${id}`, title: id, status: 'InProgress', priority: 'High', createdAt: minutesAgo(30), updatedAt: minutesAgo(1),
      comments: [], attachments: [], isEscalated: true, escalationLevel: 2, escalationAcknowledged: acknowledged, escalationAcknowledgedBy: acknowledged ? 'Anna' : null
    }) as unknown as MaintenanceTicket
    const wrapper = mount(TicketKanbanBoard, {
      props: { tickets: [card('a', false), card('b', true)] },
      global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, Icon: { template: '<span></span>' } } }
    })
    expect(wrapper.findAll('[data-testid="kanban-escalation-level"]').map(c => c.attributes('data-acknowledged'))).toEqual(['false', 'true'])
  })
})

function state(overrides: Partial<TicketEscalationState> = {}): TicketEscalationState {
  return {
    ticketId: 't-1', title: 'Gripper', status: 'InProgress', priority: 'Critical', isLineStop: false, createdAt: new Date(Date.now() - 40 * 60_000).toISOString(),
    isEscalated: true, level: 2, levelName: 'Responsible engineer', handover: 'HandOff', source: 'Matrix', rowKey: 'Critical', resolved: false, suspended: false,
    matrixVersion: 1, ladder: [], history: [], acknowledged: false, acknowledgedLevel: null, acknowledgedBy: null, acknowledgedAt: null,
    ...overrides
  }
}

describe('TicketEscalationPanel acknowledge', () => {
  const stubs = { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } }
  let current: TicketEscalationState
  let fetchMock: ReturnType<typeof vi.fn>
  beforeEach(() => {
    current = state()
    fetchMock = vi.fn(async (url: string, options?: { method?: string }) => {
      if (options?.method === 'POST' && url === '/api/v1/tickets/t-1/escalation/acknowledge') {
        current = state({ acknowledged: true, acknowledgedLevel: 2, acknowledgedBy: 'Ada Ampere', acknowledgedAt: new Date().toISOString() })
        return { id: 't-1' }
      }
      return current
    })
    vi.stubGlobal('$fetch', fetchMock)
  })

  it('acknowledges the current level and then shows who did and when', async () => {
    const wrapper = mount(TicketEscalationPanel, { props: { ticketId: 't-1' }, global: { stubs } })
    await flushPromises()
    expect(wrapper.find('[data-testid="escalation-unacknowledged"]').exists()).toBe(true)
    await wrapper.find('[data-testid="acknowledge-escalation"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/tickets/t-1/escalation/acknowledge', { method: 'POST' })
    expect(wrapper.find('[data-testid="escalation-acknowledged"]').text()).toMatch(/Acknowledged by Ada Ampere, just now \(L2\)/)
    expect(wrapper.find('[data-testid="acknowledge-escalation"]').exists()).toBe(false)
    expect(wrapper.emitted('changed')).toBeTruthy()
    wrapper.unmount()
  })

  it('offers no acknowledge without an active escalation, on a resolved ticket or without the right to act', async () => {
    for (const [overrides, canAct] of [[{ isEscalated: false }, true], [{ resolved: true }, true], [{}, false]] as const) {
      current = state(overrides)
      const wrapper = mount(TicketEscalationPanel, { props: { ticketId: 't-1', canAct }, global: { stubs } })
      await flushPromises()
      expect(wrapper.find('[data-testid="acknowledge-escalation"]').exists()).toBe(false)
      wrapper.unmount()
    }
  })
})

describe('timeline', () => {
  it('shows an acknowledgement by its note', () => {
    const events = ticketTimeline({
      createdAt: minutesAgo(60),
      changeHistory: [{ id: 'a', timestamp: minutesAgo(5), changedBy: 'Anna', field: 'escalationAcknowledged', oldValue: null, newValue: 'L2', note: 'Escalation L2 acknowledged: work picked up' }]
    }).filter(e => e.kind === 'event') as Array<{ id: string, title: string, by: string | null, detail: string | null }>
    const entry = events.find(e => e.id === 'change-a')!
    expect([entry.title, entry.by, entry.detail]).toEqual(['Escalation L2 acknowledged: work picked up', 'Anna', null])
  })
})
