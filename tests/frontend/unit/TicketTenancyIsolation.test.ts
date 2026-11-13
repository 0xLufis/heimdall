import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// The session behind each request: bearer token, active organisation and role.
const getSession = vi.fn()
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: (...args: unknown[]) => getSession(...args) } } }))
vi.mock('~~/server/utils/authProfiles', () => ({ ensureBetterAuthProfile: vi.fn(async () => undefined) }))

import listHandler from '~~/server/api/tickets/index.get'
import getHandler from '~~/server/api/tickets/[id].get'
import commentHandler from '~~/server/api/tickets/[id]/comments.post'
import patchHandler from '~~/server/api/tickets/[id].patch'
import {
  SYSTEM_TICKET_SCOPE,
  UNASSIGNED_ORGANIZATION,
  addTicketToStore,
  canSeeTicket,
  editableTicketFields,
  findCachedTicket,
  listCachedTickets,
  mapBackendTicketToStore,
  resetTicketsStore,
  upsertTicketInStore,
  type MaintenanceTicket
} from '~~/server/utils/ticketsStore'

const ORG_A = 'org-plant-a'
const ORG_B = 'org-plant-b'
const TICKET_A = '0a0a0a0a-0000-4000-8000-00000000000a'
const TICKET_B = '0b0b0b0b-0000-4000-8000-00000000000b'

function ticket(id: string, organizationId: string | null, extra: Partial<MaintenanceTicket> = {}): MaintenanceTicket & { organizationId: string | null } {
  return {
    id, organizationId, ticketNumber: `TKT-${id.slice(0, 8).toUpperCase()}`, stationId: 'st', stationName: 'ST', title: `ticket ${id}`, description: '',
    status: 'Open', priority: 'High', reportedByUserId: 'u', reportedByUserName: 'op', createdAt: new Date().toISOString(),
    updatedAt: new Date().toISOString(), slaDueAt: new Date().toISOString(), comments: [], attachments: [], changeHistory: [], ...extra
  }
}

/** A request from a signed-in technician of `organizationId` (not a platform administrator). */
function requestAs(organizationId: string | null, extra: Record<string, unknown> = {}, role = 'technician') {
  getSession.mockResolvedValue({ session: { token: `tok-${organizationId}`, activeOrganizationId: organizationId }, user: { id: `u-${organizationId}`, name: 'Tess', role } })
  const headers = { cookie: `better-auth.session_token=tok-${organizationId}.sig` }
  return { method: 'GET', headers: new Headers(headers), context: {}, node: { req: { method: 'GET', url: '/api/tickets', headers } }, ...extra } as any
}

const backendRows = (...ids: Array<[string, string | null]>) => ids.map(([id, organizationId]) => ({ id, organizationId, title: `backend ${id}`, status: 'Open', priority: 'High' }))
const httpError = (status: number) => Object.assign(new Error(`HTTP ${status}`), { response: { status }, statusCode: status })

beforeEach(() => {
  resetTicketsStore()
  getSession.mockReset()
  process.env.BACKEND_API_URL = 'http://backend:5099'
})
afterEach(() => vi.unstubAllGlobals())

describe('ticket cache partitions', () => {
  beforeEach(() => {
    addTicketToStore(ticket('tkt-a', ORG_A))
    addTicketToStore(ticket('tkt-b', ORG_B))
    addTicketToStore(ticket('tkt-global', null))
    addTicketToStore(ticket('tkt-unassigned', UNASSIGNED_ORGANIZATION))
  })

  it('shows an organisation its own and global tickets only', () => {
    const scopeA = { organizationId: ORG_A, unscoped: false }
    expect(listCachedTickets(scopeA).map(t => t.id).sort()).toEqual(['tkt-a', 'tkt-global'])
    expect(findCachedTicket(scopeA, 'tkt-b')).toBeUndefined()
    expect(findCachedTicket(scopeA, 'TKT-TKT-B')).toBeUndefined()
    expect(findCachedTicket(scopeA, 'TKT-TKT-A')?.id).toBe('tkt-a')
  })

  it('shows a caller without an organisation only global tickets, and unassigned ones to platform administrators only', () => {
    expect(listCachedTickets({ organizationId: null, unscoped: false }).map(t => t.id)).toEqual(['tkt-global'])
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE)).toHaveLength(4)
    expect(canSeeTicket({ organizationId: UNASSIGNED_ORGANIZATION, unscoped: false }, { organizationId: ORG_A })).toBe(false)
  })

  it('never takes identity or tenancy from an edit body', () => {
    expect(editableTicketFields({ id: 'x', organizationId: ORG_B, title: 'ok', comments: [] } as Partial<MaintenanceTicket>)).toEqual({ title: 'ok' })
  })

  it('keeps the cached organisation when the backend copy names none, and fails closed for new tickets', () => {
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_A, organizationId: ORG_A }))
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_A, title: 'again' }))
    expect(findCachedTicket({ organizationId: ORG_A, unscoped: false }, TICKET_A)?.title).toBe('again')

    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_B }))
    expect(findCachedTicket({ organizationId: ORG_B, unscoped: false }, TICKET_B)).toBeUndefined()
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, TICKET_B)?.organizationId).toBe(UNASSIGNED_ORGANIZATION)
  })

  it('moves a ticket when the backend reports another organisation', () => {
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_A, organizationId: ORG_A }))
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_A, organizationId: ORG_B }))
    expect(findCachedTicket({ organizationId: ORG_A, unscoped: false }, TICKET_A)).toBeUndefined()
    expect(findCachedTicket({ organizationId: ORG_B, unscoped: false }, TICKET_A)).toBeDefined()
  })
})

describe('ticket routes read as the caller', () => {
  it('lists only what the backend returns to the caller, never another tenant\'s cached tickets', async () => {
    // Organisation B's session fills the cache first.
    vi.stubGlobal('$fetch', vi.fn(async () => backendRows([TICKET_B, ORG_B])))
    const listB: any = await listHandler(requestAs(ORG_B))
    expect(listB.tickets.map((t: MaintenanceTicket) => t.id)).toEqual([TICKET_B])

    vi.stubGlobal('$fetch', vi.fn(async (_url: string, opts: any) => {
      expect(opts.headers['X-Organization-Id']).toBe(ORG_A)
      return backendRows([TICKET_A, ORG_A])
    }))
    const listA: any = await listHandler(requestAs(ORG_A))
    expect(listA.tickets.map((t: MaintenanceTicket) => t.id)).toEqual([TICKET_A])
    expect(listA.metrics.totalTickets).toBe(1)
    expect(listA.backendAvailable).toBe(true)
  })

  it('answers from the caller\'s own partition only while the backend is unreachable', async () => {
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_A, organizationId: ORG_A }))
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_B, organizationId: ORG_B }))
    vi.stubGlobal('$fetch', vi.fn(async () => { throw new Error('ECONNREFUSED') }))
    const list: any = await listHandler(requestAs(ORG_A))
    expect(list.backendAvailable).toBe(false)
    expect(list.tickets.map((t: MaintenanceTicket) => t.id)).toEqual([TICKET_A])
  })

  it('passes a backend refusal on instead of serving the cache', async () => {
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_A, organizationId: ORG_A }))
    vi.stubGlobal('$fetch', vi.fn(async () => { throw httpError(403) }))
    await expect(listHandler(requestAs(ORG_A))).rejects.toMatchObject({ statusCode: 403 })
  })

  it('404s another tenant\'s ticket even when it is cached', async () => {
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_B, organizationId: ORG_B }))
    vi.stubGlobal('$fetch', vi.fn(async () => { throw httpError(404) }))
    await expect(getHandler(requestAs(ORG_A, { context: { params: { id: TICKET_B } } }))).rejects.toMatchObject({ statusCode: 404 })
    // ... also by ticket number, which never reaches the backend lookup for a foreign cached ticket.
    vi.stubGlobal('$fetch', vi.fn(async () => []))
    await expect(getHandler(requestAs(ORG_A, { context: { params: { id: 'TKT-0B0B0B0B' } } }))).rejects.toMatchObject({ statusCode: 404 })
  })

  it('re-reads a cached ticket from the backend as the caller', async () => {
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_A, organizationId: ORG_A, title: 'cached' }))
    const fetchMock = vi.fn(async () => ({ id: TICKET_A, organizationId: ORG_A, title: 'fresh' }))
    vi.stubGlobal('$fetch', fetchMock)
    const res: any = await getHandler(requestAs(ORG_A, { context: { params: { id: 'TKT-0A0A0A0A' } } }))
    expect(res.ticket.title).toBe('fresh')
    expect(fetchMock).toHaveBeenCalledWith(`http://backend:5099/api/v1/tickets/${TICKET_A}`, expect.anything())
  })

  it('does not let another tenant comment on or edit a ticket', async () => {
    upsertTicketInStore(mapBackendTicketToStore({ id: TICKET_B, organizationId: ORG_B }))
    vi.stubGlobal('$fetch', vi.fn(async () => { throw httpError(404) }))
    await expect(commentHandler(requestAs(ORG_A, { method: 'POST', context: { params: { id: TICKET_B } }, _requestBody: JSON.stringify({ content: 'hi' }) })))
      .rejects.toMatchObject({ statusCode: 404 })
    await expect(patchHandler(requestAs(ORG_A, { method: 'PATCH', context: { params: { id: TICKET_B } }, _requestBody: JSON.stringify({ title: 'pwned' }) })))
      .rejects.toMatchObject({ statusCode: 404 })
    const stored = findCachedTicket(SYSTEM_TICKET_SCOPE, TICKET_B)!
    expect(stored.comments).toHaveLength(0)
    expect(stored.title).not.toBe('pwned')
  })

  it('ignores an organisation in a PATCH body', async () => {
    vi.stubGlobal('$fetch', vi.fn(async (_url: string, opts: any = {}) => (opts.method ? {} : { id: TICKET_A, organizationId: ORG_A })))
    const res: any = await patchHandler(requestAs(ORG_A, { method: 'PATCH', context: { params: { id: TICKET_A } }, _requestBody: JSON.stringify({ title: 'renamed', organizationId: ORG_B }) }))
    expect(res.ticket.title).toBe('renamed')
    expect(findCachedTicket({ organizationId: ORG_A, unscoped: false }, TICKET_A)?.organizationId).toBe(ORG_A)
  })
})

describe('per-organisation in-process stores', () => {
  it('keeps one tenant\'s suppliers, skills and ticket templates from another', async () => {
    const { default: suppliersPost } = await import('~~/server/api/inventory/suppliers.post')
    const { default: suppliersGet } = await import('~~/server/api/inventory/suppliers.get')
    const { default: skillsPost } = await import('~~/server/api/skills/catalog.post')
    const { default: skillsGet } = await import('~~/server/api/skills/catalog.get')
    const { default: templatesPost } = await import('~~/server/api/tickets/templates.post')
    const { default: templatesGet } = await import('~~/server/api/tickets/templates.get')

    const admin = 'engineering_admin'
    await suppliersPost(requestAs(ORG_A, { method: 'POST', _requestBody: JSON.stringify({ name: 'Tenant A Secret Supplier' }) }, admin))
    await skillsPost(requestAs(ORG_A, { method: 'POST', _requestBody: JSON.stringify({ code: 'a-only', name: 'A only', category: 'Certification' }) }, admin))
    await templatesPost(requestAs(ORG_A, { method: 'POST', _requestBody: JSON.stringify({ errorCode: 'E-A-ONLY', shortDescription: 'A only', category: 'Error' }) }, admin))

    const names = (rows: Array<{ name?: string; code?: string; errorCode?: string }>) => rows.map(r => r.name ?? r.code ?? r.errorCode)
    expect(names(await suppliersGet(requestAs(ORG_A)) as any)).toContain('Tenant A Secret Supplier')
    expect(names(await suppliersGet(requestAs(ORG_B)) as any)).not.toContain('Tenant A Secret Supplier')
    expect(names(await skillsGet(requestAs(ORG_B)) as any)).not.toContain('A only')
    expect(((await templatesGet(requestAs(ORG_A))) as any).templates.map((t: any) => t.errorCode)).toContain('E-A-ONLY')
    expect(((await templatesGet(requestAs(ORG_B))) as any).templates.map((t: any) => t.errorCode)).not.toContain('E-A-ONLY')
  })

  it('takes the partition from the session, never from a client header', async () => {
    const { organizationKeyFor, NO_ORGANIZATION_KEY } = await import('~~/server/utils/organizationPartitions')
    const event = requestAs(null)
    event.headers.set('x-organization-id', ORG_B)
    expect(await organizationKeyFor(event)).toBe(NO_ORGANIZATION_KEY)
  })
})

describe('ticket settings', () => {
  it('applies known settings only', async () => {
    const { updateTicketSettings, getTicketSettings } = await import('~~/server/utils/ticketsStore')
    updateTicketSettings({ autoAssignTickets: true, devTicketGenEnabled: true, __proto__x: 1 } as Record<string, unknown>)
    expect(getTicketSettings()).toEqual({ autoAssignTickets: true })
    updateTicketSettings({ autoAssignTickets: 'yes' })
    expect(getTicketSettings().autoAssignTickets).toBe(true)
    updateTicketSettings({ autoAssignTickets: false })
  })
})
