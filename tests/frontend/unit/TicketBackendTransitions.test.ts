import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// auto-close / retract: the backend writes history + comment and returns the ticket; the BFF
// caches it and adds nothing (no duplicates). Only BFF-only tickets are closed locally.
const state = vi.hoisted(() => ({ betterAuthUser: { id: 'u-op', name: 'Olga Operator', email: 'olga@factory.test', role: 'operator' } as any }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: state.betterAuthUser, session: { token: 'tok', activeOrganizationId: 'org-1' } })) } }
}))
vi.mock('~~/server/utils/authProfiles', () => ({ ensureBetterAuthProfile: vi.fn(async () => undefined) }))

import autoCloseHandler from '~~/server/api/tickets/[id]/auto-close.post'
import retractHandler from '~~/server/api/tickets/[id]/retract.post'
import { addTicketToStore, findCachedTicket, type MaintenanceTicket , SYSTEM_TICKET_SCOPE } from '~~/server/utils/ticketsStore'

function event(id: string, body: Record<string, unknown>) {
  const headers = { cookie: 'better-auth.session_token=tok.sig' }
  return {
    context: { params: { id } },
    method: 'POST',
    headers: new Headers(headers),
    node: { req: { headers, method: 'POST' }, res: { setHeader: () => {} } },
    path: `/api/tickets/${id}`,
    _requestBody: body
  } as any
}

function localTicket(id: string): MaintenanceTicket {
  return addTicketToStore({
    id, ticketNumber: id, stationId: 'st', stationName: 'ST', title: 't', description: '', status: 'Open', priority: 'High',
    reportedByUserId: '', reportedByUserName: 'op', createdAt: 't', updatedAt: 't', slaDueAt: 't', comments: [], attachments: [], changeHistory: []
  } as MaintenanceTicket)
}

const backendCalls: Array<{ url: string; opts: any }> = []
function backendAnswers(answer: (url: string) => unknown | Promise<unknown>) {
  backendCalls.length = 0
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
    backendCalls.push({ url, opts })
    return answer(url)
  }))
}

const httpError = (status: number) => Object.assign(new Error(`HTTP ${status}`), { response: { status }, statusCode: status, data: { message: `status ${status}` } })

beforeEach(() => { process.env.BACKEND_API_URL = 'http://backend:5099' })
afterEach(() => vi.unstubAllGlobals())

describe('POST /api/tickets/:id/auto-close', () => {
  it('lets the backend close it and caches the returned ticket without adding history or comments', async () => {
    localTicket('tk-1')
    backendAnswers(() => ({
      id: 'tk-1', title: 't', status: 'Closed',
      changeHistory: JSON.stringify([{ id: 'h1', timestamp: 't', changedBy: 'PLC', field: 'status', oldValue: 'Open', newValue: 'Closed', note: 'Auto-closed by machine' }])
    }))
    const res: any = await autoCloseHandler(event('tk-1', { clearedReason: 'cleared', controllerId: 'pc-1' }))
    expect(backendCalls[0]!.url).toBe('http://backend:5099/api/v1/tickets/tk-1/auto-close')
    expect(backendCalls[0]!.opts.headers.Authorization).toBe('Bearer tok')
    expect(res.ticket.status).toBe('Closed')
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, 'tk-1')!.changeHistory).toHaveLength(1)
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, 'tk-1')!.comments).toHaveLength(0)
  })

  it('closes a BFF-only ticket locally (with its own history) when the backend does not know it', async () => {
    localTicket('tk-local')
    backendAnswers(() => { throw httpError(404) })
    const res: any = await autoCloseHandler(event('tk-local', { clearedReason: 'cleared' }))
    expect(res.backendSynced).toBe(false)
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, 'tk-local')).toMatchObject({ status: 'Closed' })
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, 'tk-local')!.changeHistory).toHaveLength(1)
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, 'tk-local')!.comments).toHaveLength(1)
  })

  it('passes a backend refusal on and leaves the ticket alone', async () => {
    localTicket('tk-forbidden')
    backendAnswers(() => { throw httpError(403) })
    await expect(autoCloseHandler(event('tk-forbidden', {}))).rejects.toMatchObject({ statusCode: 403 })
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, 'tk-forbidden')!.status).toBe('Open')
  })

  it('answers 404 for a ticket neither side knows', async () => {
    backendAnswers(() => { throw httpError(404) })
    await expect(autoCloseHandler(event('tk-none', {}))).rejects.toMatchObject({ statusCode: 404 })
  })
})

describe('POST /api/tickets/:id/retract', () => {
  it('sends the kiosk name as retractedBy and caches the backend ticket', async () => {
    localTicket('tk-r')
    backendAnswers(() => ({ id: 'tk-r', title: 't', status: 'Closed', changeHistory: '[{"id":"h","field":"status","newValue":"Closed"}]' }))
    const res: any = await retractHandler(event('tk-r', { retractedBy: 'Kiosk Kim', reason: 'duplicate' }))
    expect(backendCalls[0]!.opts.body).toEqual({ retractedBy: 'Kiosk Kim', reason: 'duplicate' })
    expect(res.ticket.status).toBe('Closed')
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, 'tk-r')!.comments).toHaveLength(0)
  })

  it('defaults retractedBy to the signed-in user, not a placeholder', async () => {
    localTicket('tk-r2')
    backendAnswers(() => ({ id: 'tk-r2', title: 't', status: 'Closed' }))
    await retractHandler(event('tk-r2', {}))
    expect(backendCalls[0]!.opts.body.retractedBy).toBe('Olga Operator')
  })
})
