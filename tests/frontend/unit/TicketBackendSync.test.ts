import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// The session behind the request: bare token plus the active organisation.
const getSession = vi.fn()
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: (...args: unknown[]) => getSession(...args) } } }))

import { backendAuthHeaders } from '~~/server/utils/backendProxy'
import patchTicketHandler from '~~/server/api/tickets/[id].patch'
import createTicketHandler from '~~/server/api/tickets/index.post'
import reserveTicketHandler from '~~/server/api/tickets/[id]/reserve.post'
import qrPickupHandler from '~~/server/api/tickets/[id]/qr-pickup.post'
import commentHandler from '~~/server/api/tickets/[id]/comments.post'
import {
  mapBackendTicketToStore,
  toBackendTicketPayload,
  findCachedTicket,
  listCachedTickets,
  SYSTEM_TICKET_SCOPE
} from '~~/server/utils/ticketsStore'
import {
  escalationHandoverStateNumber,
  escalationHandoverStateName,
  pendingReasonNumber,
  pendingReasonName
} from '~/utils/backendTicketFields'

const requestEvent = (headers: Record<string, string>, extra: Record<string, unknown> = {}) => ({
  method: 'PATCH',
  headers: new Headers(headers),
  context: {},
  node: { req: { method: 'PATCH', url: '/api/tickets/x', headers } },
  ...extra
}) as any

describe('BFF -> backend calls run as the caller', () => {
  beforeEach(() => {
    getSession.mockReset()
    getSession.mockResolvedValue({ session: { token: 'tok-123', activeOrganizationId: 'org-line-01' }, user: { id: 'u1', name: 'Tess Tech' } })
  })
  afterEach(() => vi.unstubAllGlobals())

  it('derives the bearer and tenant from the session, never from client headers', async () => {
    const headers = await backendAuthHeaders(requestEvent({ cookie: 'better-auth.session_token=tok-123.signature', 'x-organization-id': 'org-somebody-else' }))
    expect(headers).toEqual({ Authorization: 'Bearer tok-123' })
  })

  it('maps escalation handover states to the backend enum numbers', () => {
    expect(['None', 'Notification', 'HandOff', 'ParallelWork', 'HandedOffToField'].map(v => escalationHandoverStateNumber(v))).toEqual([0, 1, 2, 3, 4])
    expect(escalationHandoverStateNumber(2)).toBe(2)
    expect(escalationHandoverStateNumber(null, 1)).toBe(1)
    expect(escalationHandoverStateNumber('Bogus', 0)).toBe(0)
    expect(escalationHandoverStateNumber(9, 0)).toBe(0)
  })

  it('sends nothing without a session token, so the backend rejects instead of guessing', async () => {
    expect(await backendAuthHeaders(requestEvent({}))).toEqual({})
    expect(await backendAuthHeaders({ node: { req: {} } } as any)).toEqual({})
    expect(getSession).not.toHaveBeenCalled()
  })

  it('syncs a ticket edit to the backend with the caller\'s session', async () => {
    const id = '0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d'
    const calls: Array<{ url: string; method: string; headers: Record<string, string>; body?: any }> = []
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      calls.push({ url, method: opts.method || 'GET', headers: opts.headers || {}, body: opts.body })
      if (!opts.method) return { id, title: 'Spindle overheating', status: 'Open', priority: 'High', pendingReason: 0, escalationHandoverState: 0 } // ticket lookup
      return {}
    }))
    const result = await patchTicketHandler(requestEvent(
      { cookie: 'better-auth.session_token=tok-123.signature' },
      { context: { params: { id } }, _requestBody: JSON.stringify({ status: 'InProgress', isEscalated: true, escalationReason: 'Line stop' }) }
    ))
    expect(result.success).toBe(true)

    // The backend is written before the answer.
    expect(calls.some(c => c.method === 'PUT')).toBe(true)
    const writes = calls.filter(c => c.method !== 'GET').map(c => `${c.method} ${c.url.replace(/^.*\/api\/v1\/tickets\//, '')}`)
    expect(writes).toEqual([`POST ${id}/escalate`, `PATCH ${id}/status`, `PUT ${id}`])
    expect(calls.filter(c => c.method === 'GET').length).toBeGreaterThan(0)
    // The backend's EscalationHandoverState is a numeric enum.
    expect(calls.find(c => c.url.endsWith('/escalate'))!.body.handoverState).toBe(1)
    expect(calls.find(c => c.method === 'PUT')!.body.escalationHandoverState).toBe(0)
    for (const call of calls) {
      expect(call.headers.Authorization, `${call.method} ${call.url}`).toBe('Bearer tok-123')
      expect(call.headers['X-Organization-Id'], `${call.method} ${call.url}`).toBeUndefined()
    }
  })

  it('answers a backend 400 with its message and keeps the stored ticket unchanged', async () => {
    const id = '0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4e'
    vi.stubGlobal('$fetch', vi.fn(async (_url: string, opts: any = {}) => {
      if (!opts.method) return { id, title: 'Spindle overheating', status: 'Open', priority: 'High', pendingReason: 0, escalationHandoverState: 0 }
      throw Object.assign(new Error('bad'), { statusCode: 400, data: { code: 1, codeName: 'InvalidInput', message: "Machine '7' was not found." } })
    }))
    const edit = () => patchTicketHandler(requestEvent(
      { cookie: 'better-auth.session_token=tok-123.signature' },
      { context: { params: { id } }, _requestBody: JSON.stringify({ title: 'Renamed', stationId: '77777777-7777-4777-8777-777777777777' }) }
    ))
    await expect(edit()).rejects.toMatchObject({ statusCode: 400, statusMessage: "Machine '7' was not found." })
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, id)?.title).toBe('Spindle overheating')

    vi.stubGlobal('$fetch', vi.fn(async (_url: string, opts: any = {}) => {
      if (!opts.method) return { id, title: 'Spindle overheating', status: 'Open', priority: 'High', pendingReason: 0, escalationHandoverState: 0 }
      throw new Error('ECONNREFUSED')
    }))
    await expect(edit()).rejects.toMatchObject({ statusCode: 502 })
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, id)?.title).toBe('Spindle overheating')
  })

  // Review ssr-bff 4.2: reserve and QR pickup wrote the BFF copy, answered success and fired the backend write
  // unawaited, so a refusal only logged and the BFF and backend diverged.
  it('reserves and picks up only once the backend accepted, and passes its refusal on', async () => {
    const id = '0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4f'
    const lookup = { id, title: 'Gripper', status: 'Open', priority: 'High', pendingReason: 0, escalationHandoverState: 0 }
    const post = (action: string) => ({
      method: 'POST',
      context: { params: { id }, auth: { user: { id: 'u1', name: 'Tess Tech' } } },
      _requestBody: JSON.stringify({})
    })
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      if (!opts.method) return lookup
      throw Object.assign(new Error('conflict'), { statusCode: 409, data: { message: 'Already reserved by Max.' } })
    }))
    await expect(reserveTicketHandler(requestEvent({ cookie: 'better-auth.session_token=tok-123.signature' }, post('reserve'))))
      .rejects.toMatchObject({ statusCode: 409, statusMessage: 'Already reserved by Max.' })
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, id)?.reservedBy).toBeFalsy()

    const calls: Array<{ url: string; body?: any; headers: Record<string, string> }> = []
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      if (!opts.method) return lookup
      calls.push({ url, body: opts.body, headers: opts.headers })
      return { ...lookup, status: url.endsWith('/qr-pickup') ? 'InProgress' : 'Open', assignedTo: 'Tess Tech' }
    }))
    const reserved: any = await reserveTicketHandler(requestEvent({ cookie: 'better-auth.session_token=tok-123.signature' }, post('reserve')))
    expect(reserved.success).toBe(true)
    expect(calls[0]).toMatchObject({ url: expect.stringMatching(new RegExp(`/api/v1/tickets/${id}/reserve$`)), body: { technician: 'Tess Tech' } })
    expect(calls[0]!.headers.Authorization).toBe('Bearer tok-123')
    const picked: any = await qrPickupHandler(requestEvent({ cookie: 'better-auth.session_token=tok-123.signature' }, post('qr-pickup')))
    expect(picked.ticket.status).toBe('InProgress')

    vi.stubGlobal('$fetch', vi.fn(async (_url: string, opts: any = {}) => {
      if (!opts.method) return lookup
      throw new Error('ECONNREFUSED')
    }))
    await expect(qrPickupHandler(requestEvent({ cookie: 'better-auth.session_token=tok-123.signature' }, post('qr-pickup'))))
      .rejects.toMatchObject({ statusCode: 502, statusMessage: 'The Heimdall backend is unavailable; the ticket was not picked up.' })
  })
})

describe('ticket enums and the backend entity shape', () => {
  it('maps pending reasons both ways; unknown BFF-only reasons travel as Custom', () => {
    expect(['None', 'Parts', 'ExternalOk', 'Action', 'SignOff', 'Custom'].map(pendingReasonNumber)).toEqual([0, 1, 2, 3, 4, 5])
    expect(pendingReasonNumber('Retracted')).toBe(5)
    expect(pendingReasonNumber(undefined)).toBe(0)
    expect(pendingReasonNumber('')).toBe(0)
    expect(pendingReasonNumber(3)).toBe(3)
    expect(pendingReasonName(1)).toBe('Parts')
    expect(pendingReasonName(0)).toBe('None')
    expect(pendingReasonName(undefined)).toBe('None')
    expect(pendingReasonName('Retracted')).toBe('Retracted')
    expect(escalationHandoverStateName(2)).toBe('HandOff')
    expect(escalationHandoverStateName(null)).toBeNull()
  })

  it('reads numeric enums from a backend ticket as names', () => {
    const t = mapBackendTicketToStore({ id: 'b1', title: 'x', pendingReason: 1, escalationHandoverState: 2 })
    expect(t.pendingReason).toBe('Parts')
    expect(t.escalationHandoverState).toBe('HandOff')
  })

  it('builds a body the backend MaintenanceTicket binds: no fabricated id, numeric enums, GUID refs only', () => {
    const payload = toBackendTicketPayload({
      id: 'tkt-123',
      title: 'T',
      description: 'D',
      stationId: 'ST-CUSTOM-01',
      controllerId: '11111111-2222-4333-8444-555555555555',
      pendingReason: 'Parts',
      escalationHandoverState: null,
      tags: ['a', 'b'],
      ticketNumber: 'TKT-1',
      comments: [],
      attachments: []
    } as any)
    expect(payload.id).toBeUndefined()
    expect(payload.pendingReason).toBe(1)
    expect(payload.escalationHandoverState).toBe(0)
    expect(payload.machineId).toBeNull()
    expect(payload.clientPcId).toBe('11111111-2222-4333-8444-555555555555')
    expect(payload.tags).toBe('a,b')
    expect(payload).not.toHaveProperty('telemetrySnapshot')
    // Server-owned (security review r9, A-2): the backend writes timing, KPI, reservation and history itself.
    for (const key of ['ticketNumber', 'comments', 'attachments', 'changeHistory', 'slaDueAt', 'stationName', 'startedAt', 'qrScannedAt', 'reactionTimeMinutes', 'reservedBy', 'resolvedAt', 'escalatedAt']) {
      expect(payload).not.toHaveProperty(key)
    }
    expect(toBackendTicketPayload({ telemetrySnapshot: { a: 1 } } as any).telemetrySnapshot).toBe('{"a":1}')
  })

  it('sends no assignee for an unassigned ticket (the cache shows "Unassigned", which is not a user)', () => {
    // A re-read unassigned ticket carries the display placeholder; an edit of it must not name "Unassigned" as the
    // assignee, which the backend refuses (400: not a member of the organisation) after the status already changed.
    const unassigned = mapBackendTicketToStore({ id: '11111111-2222-4333-8444-555555555555', title: 'T', assignedTo: null })
    expect(unassigned.assignedTechnicianName).toBe('Unassigned')
    expect(toBackendTicketPayload(unassigned).assignedTo).toBeNull()
    expect(toBackendTicketPayload({ assignedTechnicianName: ' unassigned ' } as any).assignedTo).toBeNull()
    expect(toBackendTicketPayload({ assignedTechnicianName: 'Ann A' } as any).assignedTo).toBe('Ann A')
  })
})

describe('POST /api/tickets creates in the backend first', () => {
  const backendId = '9f8e7d6c-5b4a-4c3d-8e2f-1a0b9c8d7e6f'
  beforeEach(() => {
    getSession.mockReset()
    getSession.mockResolvedValue({ session: { token: 'tok-123', activeOrganizationId: 'org-line-01' }, user: { id: 'u1', name: 'Tess Tech' } })
  })
  afterEach(() => vi.unstubAllGlobals())

  const createEvent = (body: Record<string, unknown>) => requestEvent(
    { cookie: 'better-auth.session_token=tok-123.signature', 'content-type': 'application/json' },
    { method: 'POST', node: { req: { method: 'POST', url: '/api/tickets', headers: { cookie: 'better-auth.session_token=tok-123.signature', 'content-type': 'application/json' } } }, _requestBody: JSON.stringify(body) }
  )

  it('posts a bindable body as the caller and caches the backend ticket under its GUID', async () => {
    const calls: Array<{ url: string; opts: any }> = []
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      calls.push({ url, opts })
      return { ...opts.body, id: backendId, pendingReason: opts.body.pendingReason, escalationHandoverState: opts.body.escalationHandoverState, createdAt: '2026-11-12T10:00:00Z' }
    }))
    const res: any = await createTicketHandler(createEvent({
      title: 'Robot collision on cell 3',
      description: 'Gripper hit the fixture',
      stationId: 'ROBOT-CELL-03',
      pendingReason: 'Parts',
      tags: ['robot'],
      errorCode: 'E-42',
      // Not the caller: ignored, as the backend ignores createdBy / organizationId for tenants.
      reportedByUserId: 'usr-somebody-else',
      reportedByUserName: 'Somebody Else',
      organizationId: 'org-other'
    }))

    expect(calls).toHaveLength(1)
    expect(calls[0].url).toMatch(/\/api\/v1\/tickets$/)
    expect(calls[0].opts.method).toBe('POST')
    expect(calls[0].opts.headers).toEqual({ Authorization: 'Bearer tok-123' })
    const sent = calls[0].opts.body
    expect(sent.id).toBeUndefined()
    expect(sent.pendingReason).toBe(1)
    expect(sent.escalationHandoverState).toBe(2) // collision rule: HandOff
    expect(sent.isEscalated).toBe(true)
    expect(sent.machineId).toBeNull()
    expect(sent).not.toHaveProperty('telemetrySnapshot')
    expect(sent).not.toHaveProperty('createdBy')
    expect(sent).not.toHaveProperty('organizationId')

    expect(res.success).toBe(true)
    expect(res.ticket.id).toBe(backendId)
    expect(res.ticket.stationId).toBe('ROBOT-CELL-03')
    expect(res.ticket.errorCode).toBe('E-42')
    expect(res.ticket.pendingReason).toBe('Parts')
    expect(res.ticket.escalationHandoverState).toBe('HandOff')
    expect(res.ticket.telemetrySnapshot ?? null).toBeNull()
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, backendId)).toBeDefined()
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE).some(t => String(t.id).startsWith('tkt-'))).toBe(false)
    expect(res.ticket.reportedByUserId).toBe('u1')
  })

  it('sends the picked station as machineId and keeps the assignee id beside the name (ui-review A1)', async () => {
    const stationId = '3a9d5c1e-7b2f-4e8a-9c6d-0f1e2d3c4b5a'
    const calls: Array<{ url: string; opts: any }> = []
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      calls.push({ url, opts })
      // The backend answers its entity: machineId, assignedTo as sent, createdBy the caller's name.
      return { ...opts.body, id: backendId, createdBy: 'Tess Tech', createdAt: '2026-11-26T10:00:00Z' }
    }))
    const res: any = await createTicketHandler(createEvent({
      title: 'Dispenser clogged',
      description: 'Resin nozzle blocked',
      stationId,
      stationName: 'Trickle Resin Dispensing Cell',
      assignedTechnicianId: 'demo-usr-ada',
      assignedTechnicianName: 'Ada Ampere (Demo)'
    }))
    const sent = calls[0]!.opts.body
    expect(sent.machineId).toBe(stationId)
    expect(sent.assignedTo).toBe('Ada Ampere (Demo)')
    expect(res.ticket.stationId).toBe(stationId)
    expect(res.ticket.stationName).toBe('Trickle Resin Dispensing Cell')
    expect(res.ticket.assignedTechnicianId).toBe('demo-usr-ada')
    expect(res.ticket.assignedTechnicianName).toBe('Ada Ampere (Demo)')
    expect(res.ticket.reportedByUserId).toBe('u1')
  })

  it('invents no station and takes no reporter id from the backend name', async () => {
    vi.stubGlobal('$fetch', vi.fn(async (_url: string, opts: any = {}) => ({ ...opts.body, id: backendId, createdBy: 'Tess Tech' })))
    const res: any = await createTicketHandler(createEvent({ title: 'A', description: 'B' }))
    expect(res.ticket.stationId).toBe('')
    expect(res.ticket.stationName).toBe('')
    // A re-read of the backend ticket keeps the reporter's name, never as a user id.
    const mapped = mapBackendTicketToStore({ id: backendId, title: 'A', createdBy: 'Tess Tech' })
    expect(mapped.reportedByUserId).toBe('')
    expect(mapped.reportedByUserName).toBe('Tess Tech')
  })

  it('stores nothing when the backend rejects or is down', async () => {
    const before = listCachedTickets(SYSTEM_TICKET_SCOPE).length
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('bad'), { statusCode: 400, data: { title: 'One or more validation errors occurred.' } }) }))
    await expect(createTicketHandler(createEvent({ title: 'A', description: 'B' }))).rejects.toMatchObject({ statusCode: 400 })
    // The backend's ApiError message reaches the caller (unknown assignee, foreign machine).
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('bad'), { statusCode: 400, data: { code: 1, message: "assignedTo 'Ghost' is not a known user." } }) }))
    await expect(createTicketHandler(createEvent({ title: 'A', description: 'B', assignedTechnicianName: 'Ghost' })))
      .rejects.toMatchObject({ statusCode: 400, statusMessage: "assignedTo 'Ghost' is not a known user." })
    vi.stubGlobal('$fetch', vi.fn(async () => { throw new Error('ECONNREFUSED') }))
    await expect(createTicketHandler(createEvent({ title: 'A', description: 'B' }))).rejects.toMatchObject({ statusCode: 502 })
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE).length).toBe(before)
  })
})

describe('ticket actions on unknown ids', () => {
  beforeEach(() => {
    getSession.mockReset()
    getSession.mockResolvedValue({ session: { token: 'tok-123', activeOrganizationId: 'org-line-01' }, user: { id: 'u1', name: 'Tess Tech' } })
  })
  afterEach(() => vi.unstubAllGlobals())

  it('answers 404 instead of inventing a placeholder ticket', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('not found'), { statusCode: 404 }) }))
    const id = '00000000-0000-4000-8000-00000000dead'
    const before = listCachedTickets(SYSTEM_TICKET_SCOPE).length
    const ev = (handlerPath: string) => requestEvent(
      { cookie: 'better-auth.session_token=tok-123.signature' },
      { method: 'POST', context: { params: { id } }, node: { req: { method: 'POST', url: handlerPath, headers: { cookie: 'better-auth.session_token=tok-123.signature' } } }, _requestBody: JSON.stringify({ content: 'hi' }) }
    )
    await expect(reserveTicketHandler(ev(`/api/tickets/${id}/reserve`))).rejects.toMatchObject({ statusCode: 404 })
    await expect(commentHandler(ev(`/api/tickets/${id}/comments`))).rejects.toMatchObject({ statusCode: 404 })
    await expect(patchTicketHandler(requestEvent({}, { context: { params: { id } }, _requestBody: JSON.stringify({ title: 'x' }) }))).rejects.toMatchObject({ statusCode: 404 })
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE).length).toBe(before)
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, id)).toBeUndefined()
  })
})
