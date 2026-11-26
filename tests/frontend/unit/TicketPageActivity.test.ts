import { describe, it, expect, vi, beforeEach, beforeAll } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import { ticketTimeline } from '~/utils/ticketHistory'
import { mentionsAsPlainText } from '~/utils/taskMentions'
import type { MaintenanceTicket } from '~/types/maintenance'

/**
 * Ticket page (flow review r9): the escalation panel reloads on the server's answer, not on the optimistic status
 * (C1); the timeline lists the events the ticket records next to the notes (E10); notes take @-mentions with the
 * task picker and show them as plain names, because the backend does not resolve mentions in ticket comments (E8).
 */
describe('ticket timeline and mentions (E8, E10)', () => {
  it('merges notes with the recorded events, oldest first, inventing none', () => {
    const entries = ticketTimeline({
      createdAt: '2026-11-26T08:00:00Z',
      reportedByUserName: 'Ada Ampere',
      startedAt: '2026-11-26T08:10:00Z',
      resolvedAt: '2026-11-26T09:00:00Z',
      status: 'Resolved',
      escalatedAt: '2026-11-26T08:20:00Z',
      escalatedBy: 'Hugo Hertz',
      escalationReason: 'Resin flow',
      changeHistory: [{ id: 'h1', timestamp: '2026-11-26T08:40:00Z', changedBy: 'system', field: 'status', oldValue: 'InProgress', newValue: 'Closed', note: 'Auto-closed' }],
      comments: [{ id: 'c1', createdAt: '2026-11-26T08:15:00Z' }]
    })
    expect(entries.map(e => e.kind === 'event' ? e.title : 'note')).toEqual([
      'Reported', 'Work started', 'note', 'Escalated', 'Status In progress → Closed', 'Resolved'
    ])
    expect(entries[0]).toMatchObject({ by: 'Ada Ampere' })
    // Only what the ticket records: no started / resolved event without their timestamps.
    expect(ticketTimeline({ createdAt: '2026-11-26T08:00:00Z', comments: [] }).map(e => e.id)).toEqual(['created'])
  })

  it('lists the status changes the backend records, with time and author (E10)', async () => {
    const { mapBackendTicketToStore } = await import('~~/server/utils/ticketsStore')
    // The backend's ticket as GET /api/v1/tickets/{id} answers it: changeHistory is a JSON string (TicketAuditTrail).
    const ticket = mapBackendTicketToStore({
      id: 't-1',
      title: 'Nozzle',
      createdAt: '2026-11-26T08:00:00Z',
      createdBy: 'Ada Ampere',
      status: 'Pending',
      changeHistory: JSON.stringify([
        { id: 'a', timestamp: '2026-11-26T08:05:00Z', changedBy: 'Ada Ampere', field: 'status', oldValue: 'Open', newValue: 'InProgress', note: 'Status changed' },
        { id: 'b', timestamp: '2026-11-26T08:30:00Z', changedBy: 'Hugo Hertz', field: 'status', oldValue: 'InProgress', newValue: 'Pending', note: 'Status changed' }
      ])
    })
    const events = ticketTimeline({ ...ticket, comments: [] }).filter(e => e.kind === 'event') as Array<{ title: string, by: string | null, at: string, detail: string | null }>
    expect(events.map(e => [e.title, e.by, e.at])).toEqual([
      ['Reported', 'Ada Ampere', '2026-11-26T08:00:00Z'],
      ['Status Open → In progress', 'Ada Ampere', '2026-11-26T08:05:00Z'],
      ['Status In progress → Pending', 'Hugo Hertz', '2026-11-26T08:30:00Z']
    ])
    expect(events.every(e => e.detail === null)).toBe(true)
  })

  it('shows mention tokens as plain names', () => {
    expect(mentionsAsPlainText('ask @[Hugo Hertz (Demo)](user:demo-usr-hugo) about @[NV-L1-OP030](machine:de30)')).toBe('ask @Hugo Hertz (Demo) about @NV-L1-OP030')
    expect(mentionsAsPlainText('no tokens @here')).toBe('no tokens @here')
    expect(mentionsAsPlainText(null)).toBe('')
  })
})

// ── The page ────────────────────────────────────────────────────────────────
vi.mock('vue-router', () => ({ useRoute: () => ({ params: { id: 't1' }, path: '/dashboard/tickets/t1', query: {} }), useRouter: () => ({ push: vi.fn(), replace: vi.fn() }) }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))
vi.mock('~/utils/auth-client', () => ({ authClient: { useSession: () => ref({ data: { user: { name: 'Ada Ampere' } } }), useActiveOrganization: () => ref({ data: null }) } }))

const serverTicket = ref<MaintenanceTicket>(null as unknown as MaintenanceTicket)
const tickets = ref<MaintenanceTicket[]>([])
let releaseStatus: (() => void) | null = null
const updateStatus = vi.fn(async (id: string, status: string) => {
  // Optimistic first, like useMaintenance: the shared list changes before the server answered.
  const target = tickets.value.find(t => t.id === id)
  if (target) target.status = status as MaintenanceTicket['status']
  await new Promise<void>((resolve) => { releaseStatus = resolve })
  serverTicket.value = { ...serverTicket.value, status: status as MaintenanceTicket['status'], updatedAt: '2026-11-26T10:00:00Z' }
})
vi.mock('~/composables/useMaintenance', () => ({
  useMaintenance: () => ({ tickets, updateStatus, setPending: vi.fn(), reserveTicket: vi.fn(), qrPickup: vi.fn() })
}))

const revisions: string[] = []
const PanelStub = defineComponent({
  name: 'TicketEscalationPanel',
  props: { revision: { type: String, default: '' }, ticketId: String, canAct: Boolean },
  setup(props) {
    return () => {
      revisions.push(props.revision)
      return h('div', { 'data-testid': 'panel' }, props.revision)
    }
  }
})

describe('ticket page (C1, E8)', () => {
  beforeEach(() => {
    revisions.length = 0
    serverTicket.value = {
      id: 't1', organizationId: 'org-a', ticketNumber: 'TKT-000083', stationId: 'st', stationName: 'Resin cell', title: 'Resin flow', description: 'd',
      status: 'Open', priority: 'High', createdAt: '2026-11-26T08:00:00Z', updatedAt: '2026-11-26T08:00:00Z', comments: [
        { id: 'c1', ticketId: 't1', authorName: 'Hugo', content: 'ping @[Ada Ampere](user:ada)', createdAt: '2026-11-26T08:05:00Z' }
      ], attachments: []
    } as MaintenanceTicket
    tickets.value = [{ ...serverTicket.value }]
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
      if (String(url).startsWith('/api/tickets/t1') && !String(url).includes('/comments')) return { ticket: JSON.parse(JSON.stringify(serverTicket.value)) }
      return {}
    }))
  })

  let Page: any
  // The page is large: its first import (transform) runs here, outside the test's time limit.
  beforeAll(async () => { Page = (await import('~/pages/dashboard/tickets/[id].vue')).default }, 60_000)

  const mountPage = async () => {
    const wrapper = mount(Page, {
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' },
          TicketEscalationPanel: PanelStub,
          DynamicUiExtensions: true,
          TicketServiceLog: true,
          TicketErrorDefinitionCard: true,
          TicketLinkedTasksPanel: true,
          MentionedInTasksPanel: true,
          SkeletonPanes: true
        }
      }
    })
    await flushPromises()
    return wrapper
  }

  it('reloads the escalation panel only once the server answered the status change', async () => {
    const wrapper = await mountPage()
    expect(wrapper.find('[data-testid="panel"]').text()).toContain('Open|')
    const start = wrapper.findAll('button').find(b => b.text().includes('Start'))
    expect(start).toBeTruthy()
    await start!.trigger('click')
    await flushPromises()
    // Optimistic: the page's copy says InProgress, the panel's revision is still the server's Open.
    expect(revisions.some(r => r.startsWith('InProgress'))).toBe(false)
    releaseStatus!()
    await flushPromises()
    expect(wrapper.find('[data-testid="panel"]').text()).toContain('InProgress|')
  })

  it('posts notes through the mention picker and shows stored mentions as plain names', async () => {
    const wrapper = await mountPage()
    expect(wrapper.find('[data-testid="ticket-note-input"]').attributes('role')).toBe('combobox')
    expect(wrapper.find('[data-testid="ticket-comment-text"]').text()).toBe('ping @Ada Ampere')
    expect(wrapper.find('[data-testid="ticket-timeline"]').text()).toContain('Reported')
  })
})
