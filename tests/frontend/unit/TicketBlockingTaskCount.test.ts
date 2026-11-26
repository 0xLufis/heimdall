import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'

import TicketKanbanBoard from '~/components/tickets/TicketKanbanBoard.vue'
import TicketList from '~/components/tickets/TicketList.vue'
import { blockingTaskCountOf, closeBlockedByLinkedTasks } from '~/utils/taskTracking'
import { editableTicketFields, mapBackendTicketToStore } from '~~/server/utils/ticketsStore'
import type { MaintenanceTicket } from '~/types/maintenance'

function ticket(id: string, status: MaintenanceTicket['status'], blockingTaskCount?: number): MaintenanceTicket {
  return {
    id,
    organizationId: 'org-a',
    ticketNumber: `TKT-${id}`,
    stationId: 'st-1',
    stationName: 'OP10',
    title: `Ticket ${id}`,
    description: '',
    status,
    priority: 'High',
    createdAt: '2026-11-20T08:00:00Z',
    updatedAt: '2026-11-20T08:00:00Z',
    comments: [],
    attachments: [],
    ...(blockingTaskCount === undefined ? {} : { blockingTaskCount })
  } as MaintenanceTicket
}

const stubs = { NuxtLink: { template: '<a><slot /></a>' }, Icon: { template: '<span></span>' } }

describe('blocking task count', () => {
  it('is read from the backend payload only when it was computed', () => {
    expect(blockingTaskCountOf({ blockingTaskCount: 2 })).toBe(2)
    expect(blockingTaskCountOf({ BlockingTaskCount: 0 })).toBe(0)
    // null: not computed (an entity broadcast or a PUT answer) -> unknown, not "no open tasks".
    expect(blockingTaskCountOf({ blockingTaskCount: null })).toBeUndefined()
    expect(blockingTaskCountOf({})).toBeUndefined()
    expect(blockingTaskCountOf({ blockingTaskCount: '2' })).toBeUndefined()
  })

  it('names the reason only for a ticket that is not closed and has open blocking tasks', () => {
    expect(closeBlockedByLinkedTasks({ status: 'Resolved', blockingTaskCount: 1 })).toBe('1 linked task still open')
    expect(closeBlockedByLinkedTasks({ status: 'InProgress', blockingTaskCount: 3 })).toBe('3 linked tasks still open')
    expect(closeBlockedByLinkedTasks({ status: 'Resolved', blockingTaskCount: 0 })).toBeNull()
    expect(closeBlockedByLinkedTasks({ status: 'Resolved' })).toBeNull()
    expect(closeBlockedByLinkedTasks({ status: 'Closed', blockingTaskCount: 2 })).toBeNull()
  })

  it('passes through the BFF ticket mapper and cannot be set by an edit', () => {
    const id = '11111111-2222-4333-8444-555555555555'
    expect(mapBackendTicketToStore({ id, title: 't', status: 'Resolved', blockingTaskCount: 2 }).blockingTaskCount).toBe(2)
    // Absent (not computed): the key is left out, so merging into the cache keeps the cached count.
    expect('blockingTaskCount' in mapBackendTicketToStore({ id, title: 't', status: 'Resolved', blockingTaskCount: null })).toBe(false)
    expect(editableTicketFields({ title: 'x', blockingTaskCount: 0 } as any)).toEqual({ title: 'x' })
    // The backend writes these itself and ignores them in an edit: the cache does not take them either.
    expect(editableTicketFields({ title: 'x', reservedBy: 'm', startedAt: 'a', qrScannedAt: 'b', reactionTimeMinutes: 1, resolvedAt: 'c' } as any)).toEqual({ title: 'x' })
  })
})

describe('kanban board', () => {
  const board = () => mount(TicketKanbanBoard, {
    props: { tickets: [ticket('held', 'Resolved', 2), ticket('free', 'Resolved', 0), ticket('unknown', 'Resolved')] },
    global: { stubs }
  })
  const drop = (target: any, ticketId: string) => target.trigger('drop', {
    dataTransfer: { getData: () => ticketId, setData: () => {}, dropEffect: 'move', effectAllowed: 'move' }
  })
  const closedColumn = (wrapper: ReturnType<typeof board>) => wrapper.findAll('div.w-\\[330px\\]').at(-1)!

  it('shows the open linked tasks on the card and refuses the quick close with the reason', async () => {
    const wrapper = board()
    expect(wrapper.text()).toContain('2 linked tasks still open')

    const closes = wrapper.findAll('[data-testid="kanban-quick-Closed"]')
    expect(closes).toHaveLength(3)
    expect(closes[0].attributes('aria-disabled')).toBe('true')
    expect(closes[0].attributes('title')).toBe('Cannot close: 2 linked tasks still open')
    await closes[0].trigger('click')
    expect(wrapper.emitted('moveStatus')).toBeFalsy()
    // The page shows it as a toast (no request, no 409).
    expect(wrapper.emitted('closeRefused')).toEqual([['held', 'TKT-held cannot be closed: 2 linked tasks still open.']])

    // No open tasks, or a count the backend did not send: the close goes to the backend (its 409 is the fallback).
    expect(closes[1].attributes('aria-disabled')).toBeUndefined()
    await closes[1].trigger('click')
    await closes[2].trigger('click')
    expect(wrapper.emitted('moveStatus')).toEqual([['free', 'Closed'], ['unknown', 'Closed']])
  })

  it('does not drop a ticket with open linked tasks on Closed, and says why while it is dragged there', async () => {
    const wrapper = board()
    const column = closedColumn(wrapper)
    const card = wrapper.findAll('[draggable="true"]').find(c => c.text().includes('TKT-held'))!
    await card.trigger('dragstart', { dataTransfer: { setData: () => {}, effectAllowed: 'move', setDragImage: () => {} } })
    const over = { preventDefault: () => {}, dataTransfer: { dropEffect: 'move' } }
    await column.trigger('dragover', over)
    expect(wrapper.find('[data-testid="kanban-close-blocked"]').text()).toBe('Cannot close: 2 linked tasks still open')

    await drop(column, 'held')
    expect(wrapper.emitted('moveStatus')).toBeFalsy()
    expect(wrapper.emitted('closeRefused')).toHaveLength(1)
    expect(wrapper.find('[data-testid="kanban-close-blocked"]').exists()).toBe(false)

    await drop(column, 'free')
    expect(wrapper.emitted('moveStatus')).toEqual([['free', 'Closed']])
  })
})

describe('ticket list', () => {
  it('disables Close with the reason for a ticket whose linked tasks are open', async () => {
    const wrapper = mount(TicketList, {
      props: { tickets: [ticket('held', 'Resolved', 1), ticket('free', 'Resolved', 0)] },
      global: { stubs }
    })
    const blocked = wrapper.find('[data-testid="ticket-list-close-blocked"]')
    expect(blocked.text()).toContain('1 linked task still open')
    expect(blocked.attributes('title')).toBe('Cannot close: 1 linked task still open')
    expect(blocked.find('button').attributes('disabled')).toBeDefined()

    const close = wrapper.findAll('button').filter(b => b.text() === 'Close' && b.attributes('disabled') === undefined)
    expect(close).toHaveLength(1)
    await close[0].trigger('click')
    expect(wrapper.emitted('moveStatus')).toEqual([['free', 'Closed']])
  })
})
