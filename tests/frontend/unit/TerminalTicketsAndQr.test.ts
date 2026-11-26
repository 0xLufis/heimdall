import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import {
  toTerminalTicketView,
  terminalTicketsForStation,
  TERMINAL_TICKET_LIMIT,
  TERMINAL_TICKET_COMMENT_LIMIT
} from '~~/server/utils/terminalTickets'
import TerminalTicketDetail from '../../../src/frontend/web/app/components/terminal/TerminalTicketDetail.vue'
import TerminalQrCard from '../../../src/frontend/web/app/components/terminal/TerminalQrCard.vue'

const repoRoot = resolve(__dirname, '../../..')

const ticket = (over: Record<string, any> = {}): any => ({
  id: 't-1',
  ticketNumber: 'TKT-1001',
  stationId: 'm-op60',
  stationName: 'OP060 Vision',
  title: '[ERR-MECH-02] Mechanical Jam / Feeder Error',
  description: 'Part jammed in the feeder track.',
  status: 'InProgress',
  priority: 'High',
  category: 'Error',
  isLineStop: true,
  errorCode: 'ERR-MECH-02',
  reportedByUserId: 'u-secret',
  reportedByUserName: 'Station operator',
  assignedTechnicianId: 'u-tech',
  assignedTechnicianName: 'Ana Tech',
  escalationReason: 'internal',
  createdAt: '2026-11-12T08:00:00.000Z',
  updatedAt: '2026-11-12T08:30:00.000Z',
  comments: [],
  ...over
})

const comment = (createdAt: string, content: string) => ({
  id: `c-${createdAt}`, ticketId: 't-1', authorUserId: 'u-secret', authorName: 'Ana Tech', content, createdAt,
  attachments: [{ id: 'a1', fileName: 'x.png' }]
})

describe('kiosk ticket projection (server)', () => {
  it('keeps what the read-only view shows and drops user ids, attachments and escalation internals', () => {
    const view = toTerminalTicketView(ticket({
      comments: [
        comment('2026-11-12T08:10:00.000Z', 'first'),
        comment('2026-11-12T08:40:00.000Z', 'newest'),
        comment('2026-11-12T08:20:00.000Z', '   '),
        comment('2026-11-12T08:30:00.000Z', 'third'),
        comment('2026-11-12T08:15:00.000Z', 'second')
      ]
    }))

    expect(view).toMatchObject({
      ticketNumber: 'TKT-1001', description: 'Part jammed in the feeder track.', isLineStop: true,
      errorCode: 'ERR-MECH-02', assignedTechnicianName: 'Ana Tech', reportedByUserName: 'Station operator'
    })
    const json = JSON.stringify(view)
    expect(json).not.toContain('u-secret')
    expect(json).not.toContain('u-tech')
    expect(json).not.toContain('x.png')
    expect(json).not.toContain('escalation')
    // Newest first, blank ones skipped, at most the limit.
    expect(view.comments.map(c => c.content)).toEqual(['newest', 'third', 'second'].slice(0, TERMINAL_TICKET_COMMENT_LIMIT))
    expect(Object.keys(view.comments[0]!).sort()).toEqual(['authorName', 'content', 'createdAt'])
  })

  it('reports a pending reason only while the ticket is pending', () => {
    expect(toTerminalTicketView(ticket({ status: 'Pending', pendingReason: 'SparePart' })).pendingReason).toBe('SparePart')
    expect(toTerminalTicketView(ticket({ status: 'Pending', pendingReason: 'None' })).pendingReason).toBeUndefined()
    expect(toTerminalTicketView(ticket({ status: 'InProgress', pendingReason: 'SparePart' })).pendingReason).toBeUndefined()
  })

  it('lists the station\'s tickets by id, identifier or name, never by empty values, up to the limit', () => {
    const machine = { id: 'm-op60', name: 'OP060 Vision', customIdentifier: 'OP060' }
    const tickets = [
      ticket({ id: 'a', stationId: 'm-op60' }),
      ticket({ id: 'b', stationId: 'OP060', stationName: 'renamed' }),
      ticket({ id: 'c', stationId: 'other', stationName: 'OP060 Vision' }),
      ticket({ id: 'd', stationId: 'other', stationName: 'Other' }),
      ticket({ id: 'e', stationId: '', stationName: '' })
    ]
    expect(terminalTicketsForStation(tickets, machine).map(t => t.id)).toEqual(['a', 'b', 'c'])

    // A machine without identifier or name must not pick up tickets that have no station.
    expect(terminalTicketsForStation(tickets, { id: 'm-x' }).map(t => t.id)).toEqual([])

    // Closed tickets fill the list up to the limit; open ones are all listed (review terminal-22).
    const closed = Array.from({ length: TERMINAL_TICKET_LIMIT + 3 }, (_, i) => ticket({ id: `c${i}`, status: i % 2 ? 'Closed' : 'Resolved' }))
    expect(terminalTicketsForStation(closed, machine)).toHaveLength(TERMINAL_TICKET_LIMIT)
    const open = Array.from({ length: TERMINAL_TICKET_LIMIT + 3 }, (_, i) => ticket({ id: `n${i}` }))
    expect(terminalTicketsForStation(open, machine)).toHaveLength(TERMINAL_TICKET_LIMIT + 3)
  })

  it('lists the station\'s open tickets first, line stops first, so an old open one is not pushed out (review terminal-22)', () => {
    const machine = { id: 'm-op60', name: 'OP060 Vision', customIdentifier: 'OP060' }
    const at = (hour: number) => `2026-11-12T${String(hour).padStart(2, '0')}:00:00.000Z`
    const tickets = [
      ticket({ id: 'stop-0610', status: 'Open', isLineStop: true, createdAt: '2026-11-12T06:10:00.000Z' }),
      ...[7, 8, 9, 10, 11].map(h => ticket({ id: `closed-${h}`, status: 'Closed', isLineStop: false, createdAt: at(h) })),
      ticket({ id: 'open-12', status: 'InProgress', isLineStop: false, createdAt: at(12) })
    ]
    const views = terminalTicketsForStation(tickets, machine)
    expect(views.map(v => v.id)).toEqual(['stop-0610', 'open-12', 'closed-11', 'closed-10', 'closed-9'])
    expect(views.map(v => v.isOpen)).toEqual([true, true, false, false, false])
  })
})

const station = { id: 'm-op60', name: 'OP060 Vision', displayName: 'OP060 Vision Inspection', customIdentifier: 'OP060', machineType: 'Vision', groupId: 'line-7' }

function qrParams(wrapper: ReturnType<typeof mount>) {
  const url = new URL(wrapper.get('[data-testid="terminal-qr-url"]').text())
  return { path: url.pathname, params: Object.fromEntries(url.searchParams) }
}

describe('kiosk read-only ticket view', () => {
  it('shows the ticket without any control that could change it', () => {
    const wrapper = mount(TerminalTicketDetail, {
      props: { ticket: toTerminalTicketView(ticket({ comments: [comment('2026-11-12T08:40:00.000Z', 'Feeder cleared, testing')] })), station }
    })
    const text = wrapper.text()
    expect(text).toContain('TKT-1001')
    expect(text).toContain('Mechanical Jam')
    expect(text).toContain('Part jammed in the feeder track.')
    expect(text).toContain('Ana Tech')
    expect(text).toContain('Line stop')
    expect(text).toContain('Read-only')
    expect(text).toContain('Feeder cleared, testing')
    expect(wrapper.findAll('input, textarea, select')).toHaveLength(0)
    // Back and Show QR are the only buttons.
    expect(wrapper.findAll('button').map(b => b.attributes('data-testid'))).toEqual(['terminal-ticket-back', 'terminal-ticket-qr'])
  })

  it('says Unknown, not "Not checked in", when the server does not report the check-in (review terminal-07)', () => {
    const facts = (over: Record<string, unknown>) => {
      const wrapper = mount(TerminalTicketDetail, { props: { ticket: { ...toTerminalTicketView(ticket()), ...over } as any, station } })
      return Object.fromEntries(wrapper.findAll('dl > div').map(d => [d.get('dt').text(), d.get('dd').text()]))
    }
    expect(facts({ qrScannedAt: undefined })['Technician on site']).toBe('Unknown')
    expect(facts({ qrScannedAt: null })['Technician on site']).toBe('Not checked in')
    expect(facts({ qrScannedAt: '2026-11-12T08:20:00.000Z' })['Technician on site']).toMatch(/^2026-11-12 \d{2}:20$/)
    const started = facts({ startedAt: '2026-11-12T08:25:00.000Z', resolvedAt: '2026-11-12T09:00:00.000Z', issueType: 'Maintenance', updatedAt: undefined })
    expect(started['Work started']).toMatch(/^2026-11-12 \d{2}:25$/)
    expect(started['Resolved']).toMatch(/^2026-11-12 \d{2}:00$/)
    expect(started['Type']).toBe('Maintenance')
    expect(started).not.toHaveProperty('Updated')
    // A session ticket the backend says nobody checked in to (null in the store) reads "Not checked in".
    expect(toTerminalTicketView(ticket({ qrScannedAt: null })).qrScannedAt).toBeNull()
  })

  it('goes back to the list', async () => {
    const wrapper = mount(TerminalTicketDetail, { props: { ticket: toTerminalTicketView(ticket()), station } })
    await wrapper.get('[data-testid="terminal-ticket-back"]').trigger('click')
    expect(wrapper.emitted('close')).toHaveLength(1)
  })

  it('shows a check-in QR code for the ticket, or one that opens it on a phone', async () => {
    const wrapper = mount(TerminalTicketDetail, { props: { ticket: toTerminalTicketView(ticket()), station } })
    expect(wrapper.find('[data-testid="terminal-qr-card"]').exists()).toBe(false)

    await wrapper.get('[data-testid="terminal-ticket-qr"]').trigger('click')
    expect(wrapper.get('[data-testid="terminal-qr-image"]').attributes('src')).toMatch(/^data:image\/svg\+xml/)
    let qr = qrParams(wrapper)
    expect(qr.path).toBe('/mobile/action')
    expect(qr.params).toEqual({ action: 'check-in', stationId: 'OP060', ticketId: 't-1' })

    await wrapper.get('[data-testid="terminal-qr-action-view-ticket"]').trigger('click')
    qr = qrParams(wrapper)
    expect(qr.params).toEqual({ action: 'view-ticket', stationId: 'OP060', ticketId: 't-1' })

    await wrapper.get('[data-testid="terminal-qr-close"]').trigger('click')
    expect(wrapper.find('[data-testid="terminal-qr-card"]').exists()).toBe(false)
  })
})

describe('kiosk QR code of a Closed ticket (409 TicketAlreadyClosed on pick-up)', () => {
  it('offers no check-in, only opening the ticket on a phone, and says why', async () => {
    const wrapper = mount(TerminalTicketDetail, { props: { ticket: toTerminalTicketView(ticket({ status: 'Closed' })), station } })
    await wrapper.get('[data-testid="terminal-ticket-qr"]').trigger('click')
    expect(wrapper.find('[data-testid="terminal-qr-action-check-in"]').exists()).toBe(false)
    expect(qrParams(wrapper).params).toEqual({ action: 'view-ticket', stationId: 'OP060', ticketId: 't-1' })
    expect(wrapper.get('[data-testid="terminal-qr-closed"]').text()).toContain('closed')
  })

  it('drops the check-in when the shown ticket is closed meanwhile', async () => {
    const wrapper = mount(TerminalQrCard, { props: { station, ticket: { id: 't-1', ticketNumber: 'TKT-1001', status: 'InProgress' } } })
    expect(qrParams(wrapper).params.action).toBe('check-in')
    await wrapper.setProps({ ticket: { id: 't-1', ticketNumber: 'TKT-1001', status: 'Closed' } })
    expect(qrParams(wrapper).params.action).toBe('view-ticket')
  })
})

describe('kiosk station QR code', () => {
  it('opens incident reporting for the station on a phone, or the station page', async () => {
    const wrapper = mount(TerminalQrCard, { props: { station } })
    let qr = qrParams(wrapper)
    expect(qr.params).toEqual({ action: 'report-incident', stationId: 'OP060', machineType: 'Vision', groupId: 'line-7' })
    expect(wrapper.text()).toContain('OP060 Vision Inspection')

    await wrapper.get('[data-testid="terminal-qr-action-view-station"]').trigger('click')
    qr = qrParams(wrapper)
    expect(qr.params).toEqual({ action: 'view-station', stationId: 'OP060' })

    await wrapper.get('[data-testid="terminal-qr-close"]').trigger('click')
    expect(wrapper.emitted('close')).toHaveLength(1)
  })
})

describe('kiosk station QR code without a known type or line (review terminal-16)', () => {
  it('reports incidents for the station without a machine type or group it does not know', () => {
    const wrapper = mount(TerminalQrCard, { props: { station: { ...station, machineType: null, groupId: null } } })
    expect(qrParams(wrapper).params).toEqual({ action: 'report-incident', stationId: 'OP060' })
  })
})

describe('kiosk page wiring', () => {
  const page = readFileSync(resolve(repoRoot, 'src/frontend/web/app/pages/terminal/machine/[id].vue'), 'utf8')

  it('offers the station QR code and tappable read-only tickets in both layouts', () => {
    expect(page.match(/data-testid="terminal-station-qr"/g)).toHaveLength(2)
    expect(page.match(/data-testid="terminal-ticket-row"/g)).toHaveLength(2)
    expect(page.match(/<TerminalTicketDetail/g)).toHaveLength(2)
    expect(page.match(/<TerminalQrCard/g)).toHaveLength(2)
  })

  it('keeps them as panels in the page, not modal overlays', () => {
    for (const file of ['TerminalTicketDetail.vue', 'TerminalQrCard.vue']) {
      const src = readFileSync(resolve(repoRoot, 'src/frontend/web/app/components/terminal', file), 'utf8')
      expect(src).not.toMatch(/\bfixed\b|\binset-0\b|<Dialog|<Sheet/)
    }
  })
})
