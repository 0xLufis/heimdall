import { describe, it, expect, vi, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import fs from 'node:fs'
import path from 'node:path'
import TicketDetailDrawer from '~/components/tickets/TicketDetailDrawer.vue'
import { translate } from '~/composables/useAppI18n'
import type { MaintenanceTicket } from '~/types/maintenance'

/**
 * Reserve, QR pick-up and pending on a Closed ticket answer 409 `TicketAlreadyClosed` (the backend's message says to
 * reopen it first): the app shows that message instead of a generic failure, and does not offer the actions on a
 * Closed ticket.
 */
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), toast) }))

const CLOSED_MESSAGE = 'The ticket is closed; reopen it (status change) before reserving, picking it up or setting it pending.'
const ticket = (over: Partial<MaintenanceTicket> = {}): MaintenanceTicket => ({
  id: '0c1d0000-0000-4000-8000-000000000001', organizationId: 'org-a', ticketNumber: 'TKT-000001', stationId: 'OP060', title: 'Feeder jam', description: '',
  status: 'Open', priority: 'High', createdAt: '2026-11-20T08:00:00Z', updatedAt: '2026-11-20T08:00:00Z', comments: [], attachments: [], ...over
} as MaintenanceTicket)

afterEach(() => { vi.unstubAllGlobals(); toast.error.mockClear() })

describe('ticket drawer: QR pick-up refused because the ticket was closed meanwhile', () => {
  it('shows the backend\'s TicketAlreadyClosed message', async () => {
    // The BFF relays the backend's 4xx with its message as statusMessage and the ApiError as data.
    const refusal = Object.assign(new Error('409'), {
      statusCode: 409,
      data: { statusCode: 409, statusMessage: CLOSED_MESSAGE, data: { code: 2004, codeName: 'TicketAlreadyClosed', message: CLOSED_MESSAGE } }
    })
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
      if (String(url).endsWith('/qr-pickup')) throw refusal
      if (String(url).includes('/task-links')) return { ticketId: ticket().id, ticketStatus: 'Open', canClose: true, closureBlockedReason: null, links: [] }
      return {}
    }))
    const wrapper = mount(TicketDetailDrawer, { props: { ticket: ticket(), open: true } })
    await wrapper.findAll('button').find(b => b.text().includes('Scan & Pickup Ticket'))!.trigger('click')
    await flushPromises()
    expect(toast.error).toHaveBeenCalledWith(CLOSED_MESSAGE)
  })

  it('offers no QR pick-up on a Closed ticket', () => {
    const wrapper = mount(TicketDetailDrawer, { props: { ticket: ticket({ status: 'Closed' }), open: true } })
    expect(wrapper.text()).not.toContain('Scan & Pickup Ticket')
  })
})

describe('ticket page and board', () => {
  const read = (rel: string) => fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app', rel), 'utf-8')

  it('the ticket page hides claim and QR pick-up on a Closed ticket and shows refusals with the server\'s message', () => {
    const page = read('pages/dashboard/tickets/[id].vue')
    expect(page).toMatch(/v-if="localTicket\.status === 'Closed'"[^>]*data-testid="ticket-closed-actions-note"/)
    // The fallbacks are messages (i18n): the server's message wins, the key's text is shown only without one.
    const fallbacks = { 'tickets.toast.reserveFailed': 'Failed to reserve ticket.', 'tickets.toast.qrPickupFailed': 'Failed to log QR pickup.', 'tickets.toast.pendingFailed': 'Failed to put ticket in Pending state.' }
    for (const [key, text] of Object.entries(fallbacks)) {
      expect(page).toContain(`fetchErrorMessage(err, t('${key}'))`)
      expect(translate('en', key)).toBe(text)
    }
  })

  it('the ticket list\'s reserve and pick-up report a refusal instead of failing silently', () => {
    const page = read('pages/dashboard/tickets/index.vue')
    expect(page).toContain('fetchErrorMessage(err, t(\'tickets.list.reserveFailed\'))')
    expect(page).toContain('fetchErrorMessage(err, t(\'tickets.list.pickupFailed\'))')
    expect(translate('en', 'tickets.list.reserveFailed')).toBe('The ticket could not be reserved.')
    expect(translate('en', 'tickets.list.pickupFailed')).toBe('The ticket could not be picked up.')
  })
})
