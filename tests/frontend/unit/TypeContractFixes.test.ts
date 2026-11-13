import { describe, it, expect, vi } from 'vitest'

vi.mock('~~/server/utils/authProfiles', () => ({ ensureBetterAuthProfile: vi.fn(async () => undefined) }))

import { ticketApiPath } from '~/utils/ticketApiPaths'
import { ExternalEnterpriseMaintenanceAdapter } from '~/services/maintenance/ExternalEnterpriseMaintenanceAdapter'
import { adminPluginRoles } from '~/utils/adminPluginRoles'
import { HEIMDALL_ROLES } from '~/utils/roles'
import {
  addTicketToStore,
  addCommentToTicket,
  autoCloseTicketInStore,
  type MaintenanceTicket,
  SYSTEM_TICKET_SCOPE
} from '~~/server/utils/ticketsStore'

/** Contracts the typecheck pass (vue-tsc) surfaced as real bugs, pinned at runtime. */
describe('type contract fixes', () => {
  it('ticketApiPath encodes the id', () => {
    expect(ticketApiPath('abc')).toBe('/api/tickets/abc')
    expect(ticketApiPath('a/b?c')).toBe('/api/tickets/a%2Fb%3Fc')
  })

  it('the enterprise CMMS adapter implements every workflow transition', async () => {
    const adapter = new ExternalEnterpriseMaintenanceAdapter({ systemType: 'CUSTOM', endpointUrl: 'http://cmms' })
    expect((await adapter.setPending('t1', 'Parts', 'waiting')).status).toBe('Pending')
    expect((await adapter.escalate('t1', 'stuck', 'alice')).isEscalated).toBe(true)
    expect((await adapter.resolveEscalation('t1', 'alice')).isEscalated).toBe(false)
    expect((await adapter.reserveTicket('t1', 'bob')).reservedBy).toBe('bob')
    expect((await adapter.qrPickup('t1', 'bob')).status).toBe('InProgress')
    expect((await adapter.editWithHistory('t1', { title: 'x' }, 'bob')).title).toBe('x')
    expect((await adapter.getMetrics()).escalatedCount).toBe(0)
  })

  it('the client admin plugin knows every Heimdall role', () => {
    for (const role of HEIMDALL_ROLES) expect(adminPluginRoles[role]).toBeDefined()
  })

  it('machine auto-close comments get an id, the ticket id and a timestamp', () => {
    const ticket = addTicketToStore({
      id: 'tc-auto-1', ticketNumber: 'TKT-1', stationId: 'st-1', stationName: 'ST 1', title: 't', description: '',
      status: 'Open', priority: 'High', reportedByUserId: '', reportedByUserName: 'op',
      createdAt: new Date().toISOString(), updatedAt: new Date().toISOString(), slaDueAt: new Date().toISOString(),
      comments: [], attachments: []
    } as MaintenanceTicket)
    autoCloseTicketInStore(SYSTEM_TICKET_SCOPE, ticket.id, { clearedReason: 'cleared' })
    const comment = ticket.comments.at(-1)!
    expect(comment.id).toBeTruthy()
    expect(comment.ticketId).toBe(ticket.id)
    expect(Date.parse(comment.createdAt)).not.toBeNaN()
    const explicit = addCommentToTicket(SYSTEM_TICKET_SCOPE, ticket.id, { id: 'c-1', authorUserId: 'u', authorName: 'U', content: 'hi' })
    expect(explicit?.id).toBe('c-1')
  })
})
