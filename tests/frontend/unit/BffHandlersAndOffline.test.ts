import { describe, it, expect } from 'vitest'
import {
  listCachedTickets,
  upsertTicketInStore,
  findCachedTicket,
  updateTicketInStore,
  addCommentToTicket,
  type MaintenanceTicket,
  SYSTEM_TICKET_SCOPE
} from '~~/server/utils/ticketsStore'
import { useTestDatabase } from '~~/vitest.database'

// The code under test writes Better-Auth profiles: open the test database before the tests.
useTestDatabase()

describe('Nitro BFF Handlers & Ticket Store Logic', () => {
  const sampleTicket: MaintenanceTicket = {
    id: 'tkt-001',
    ticketNumber: 'TKT-2026-0001',
    stationId: 'STATION-OP10-01',
    stationName: 'OP10 Machining Cell',
    title: 'Spindle Bearing Overheating',
    description: 'Bearing temp exceeding 75C',
    status: 'Open',
    priority: 'Critical',
    reportedByUserId: 'usr-op-01',
    reportedByUserName: 'Test Operator',
    createdAt: new Date().toISOString(),
    updatedAt: new Date().toISOString(),
    slaDueAt: new Date(Date.now() + 8 * 3600 * 1000).toISOString(),
    comments: [],
    attachments: []
  }

  it('initializes ticket store and manages industrial maintenance tickets', () => {
    const store = listCachedTickets(SYSTEM_TICKET_SCOPE)
    expect(Array.isArray(store)).toBe(true)

    upsertTicketInStore({ ...sampleTicket })
    const op10Ticket = findCachedTicket(SYSTEM_TICKET_SCOPE, 'tkt-001')
    expect(op10Ticket).toBeDefined()
    expect(op10Ticket?.stationId).toBe('STATION-OP10-01')
    expect(op10Ticket?.priority).toBe('Critical')
  })

  it('adds a new ticket to store and generates correct properties', () => {
    const initialCount = listCachedTickets(SYSTEM_TICKET_SCOPE).length
    const newTkt = upsertTicketInStore({
      id: 'tkt-test-99',
      ticketNumber: 'TKT-2026-9999',
      stationId: 'STATION-OP40-04',
      stationName: 'OP40 Packaging Unit',
      title: 'Conveyor Belt Motor Jam',
      description: 'Motor thermal overload tripped',
      status: 'Open',
      priority: 'High',
      reportedByUserId: 'usr-op-04',
      reportedByUserName: 'Test Operator',
      createdAt: new Date().toISOString(),
      updatedAt: new Date().toISOString(),
      slaDueAt: new Date(Date.now() + 8 * 3600 * 1000).toISOString(),
      comments: [],
      attachments: []
    })

    expect(listCachedTickets(SYSTEM_TICKET_SCOPE).length).toBe(initialCount + 1)
    expect(newTkt.id).toBe('tkt-test-99')
  })

  it('updates ticket status and records resolvedAt timestamp', () => {
    upsertTicketInStore({
      ...sampleTicket,
      id: 'tkt-003',
      ticketNumber: 'TKT-2026-0003',
      status: 'InProgress'
    })
    const updated = updateTicketInStore(SYSTEM_TICKET_SCOPE, 'tkt-003', { status: 'Resolved' })
    expect(updated).toBeDefined()
    expect(updated?.status).toBe('Resolved')
    expect(updated?.resolvedAt).toBeDefined()
  })

  it('adds technician comments to ticket timeline', () => {
    const comment = addCommentToTicket(SYSTEM_TICKET_SCOPE, 'tkt-001', {
      id: 'c-test-1',
      ticketId: 'tkt-001',
      authorUserId: 'usr-tech-01',
      authorName: 'Gábor Varga',
      content: 'Replacement bearing delivered from store room.',
      createdAt: new Date().toISOString()
    })

    expect(comment).toBeDefined()
    const tkt = findCachedTicket(SYSTEM_TICKET_SCOPE, 'tkt-001')
    expect(tkt?.comments.some(c => c.id === 'c-test-1')).toBe(true)
  })
})
