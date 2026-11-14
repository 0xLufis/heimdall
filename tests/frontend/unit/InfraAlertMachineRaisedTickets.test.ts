import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// POST /api/infra/alerts/evaluate: an alert on a backend machine becomes a backend machine-raised
// ticket, sent with the BFF service key (the backend's machine-raised endpoint needs it or an agent key).
const state = vi.hoisted(() => ({ user: null as any, org: 'org-a' as string | undefined }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.user ? { user: state.user, session: { token: 't', activeOrganizationId: state.org } } : null)) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))
vi.mock('~~/server/utils/authProfiles', () => ({ ensureBetterAuthProfile: vi.fn(async () => undefined) }))

import handler from '~~/server/api/infra/alerts/evaluate.post'
import { clearDedupWindow, infraAlarmCode } from '~~/server/utils/infraAlertAutoTicketing'
import { raiseMachineTicket } from '~~/server/utils/machineRaisedTickets'
import { resetTicketsStore, listCachedTickets, SYSTEM_TICKET_SCOPE } from '~~/server/utils/ticketsStore'

const MACHINE = '10101010-1010-4010-8010-101010101010'
const TICKET = '20202020-2020-4020-8020-202020202020'
const KEY = 'svc-key-0123456789abcdef0123456789abcdef'

let calls: Array<{ url: string; opts: any }> = []
let answer: (url: string, opts: any) => any

function post(body: unknown) {
  const headers = { cookie: 'better-auth.session_token=t.sig' }
  return handler({ method: 'POST', context: {}, headers: new Headers(headers), node: { req: { method: 'POST', url: '/api/infra/alerts/evaluate', headers }, res: {} }, path: '/api/infra/alerts/evaluate', _requestBody: JSON.stringify(body) } as any)
}

function httpError(status: number) {
  return Object.assign(new Error(`HTTP ${status}`), { response: { status }, statusCode: status, data: {} })
}

beforeEach(() => {
  resetTicketsStore()
  clearDedupWindow()
  calls = []
  state.user = { id: 'u-1', name: 'Eng', email: 'e@x', role: 'engineer' }
  state.org = 'org-a'
  process.env.NODE_ENV = 'development'
  process.env.BACKEND_API_URL = 'http://backend.test'
  process.env.HEIMDALL_BFF_SERVICE_KEY = KEY
  answer = (url) => {
    if (url.endsWith(`/api/v1/Machine/${MACHINE}`)) return { id: MACHINE }
    if (url.endsWith('/api/v1/tickets/machine-raised')) return { ticketId: TICKET, ticketNumber: 'TKT-000042' }
    if (url.endsWith(`/api/v1/tickets/${TICKET}`)) return { id: TICKET, ticketNumber: 'TKT-000042', organizationId: 'org-a', title: 'x', status: 'Open', priority: 'Medium' }
    throw httpError(404)
  }
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
    calls.push({ url, opts })
    const res = answer(url, opts)
    if (res instanceof Error) throw res
    return res
  }))
})

afterEach(() => {
  vi.unstubAllGlobals()
  delete process.env.HEIMDALL_BFF_SERVICE_KEY
})

describe('infrastructure alerts on backend machines', () => {
  it('raises a machine-raised ticket with the service key, never the session bearer', async () => {
    const res: any = await post({ alertType: 'certificate_expiring', machineIdentifier: MACHINE, hostname: 'IPC-1', message: 'expires in 5 days' })
    const raised = calls.find(c => c.url.endsWith('/tickets/machine-raised'))!
    expect(raised.opts.headers).toEqual({ 'X-Heimdall-Service-Key': KEY })
    expect(raised.opts.body).toMatchObject({ machineId: MACHINE, alarmCode: 'INFRA-CERTIFICATE-EXPIRING', priority: 'Medium', isLineStop: false, controllerSource: 'IPC-1' })
    // The caller's visibility of the machine was checked as the caller first.
    expect(calls[0].url).toBe(`http://backend.test/api/v1/Machine/${MACHINE}`)
    expect(calls[0].opts.headers.Authorization).toBe('Bearer t')
    expect(res.ticket).toMatchObject({ generated: true, ticketId: TICKET, ticketNumber: 'TKT-000042', storedIn: 'backend' })
    // The number comes with the machine-raised response: the ticket is not read back.
    expect(calls.some(c => c.url.endsWith(`/api/v1/tickets/${TICKET}`))).toBe(false)

    // Flapping alert: deduplicated against the backend ticket's number, no second raise.
    const again: any = await post({ alertType: 'certificate_expiring', machineIdentifier: MACHINE, hostname: 'IPC-1' })
    expect(again.ticket).toMatchObject({ generated: false, deduplicatedWith: 'TKT-000042' })
    expect(calls.filter(c => c.url.endsWith('/tickets/machine-raised'))).toHaveLength(1)
  })

  it('reads the ticket back only when the backend response has no number (older backend)', async () => {
    const current = answer
    answer = (url, opts) => url.endsWith('/api/v1/tickets/machine-raised')
      ? { ticketId: TICKET }
      : current(url, opts)
    const res: any = await post({ alertType: 'certificate_expiring', machineIdentifier: MACHINE, hostname: 'IPC-1' })
    expect(res.ticket).toMatchObject({ ticketId: TICKET, ticketNumber: 'TKT-000042' })
    const readBack = calls.find(c => c.url.endsWith(`/api/v1/tickets/${TICKET}`))!
    expect(readBack.opts.headers.Authorization).toBe('Bearer t')
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE).map(t => t.ticketNumber)).toEqual(['TKT-000042'])
  })

  it('maps the machine-raised receipt to id, number and error resolution only', async () => {
    const noResolution = { errorResolution: null, errorDefinitionId: null, errorDefinitionVersion: null }
    await expect(raiseMachineTicket({ machineId: MACHINE, alarmCode: 'A', title: 't', priority: 'High', isLineStop: false }))
      .resolves.toEqual({ ticketId: TICKET, ticketNumber: 'TKT-000042', ...noResolution })
    // PascalCase bodies map too; anything else (an older backend's assignee) is dropped.
    answer = () => ({ TicketId: TICKET, TicketNumber: 'TKT-000043', AssignedTo: 'someone' })
    await expect(raiseMachineTicket({ machineId: MACHINE, alarmCode: 'A', title: 't', priority: 'High', isLineStop: false }))
      .resolves.toEqual({ ticketId: TICKET, ticketNumber: 'TKT-000043', ...noResolution })
    // The versioned error catalog: how the backend resolved the reported code.
    answer = () => ({ ticketId: TICKET, ticketNumber: 'TKT-000044', errorResolution: 'CatalogRevision', errorDefinitionId: 'd-1', errorDefinitionVersion: 2 })
    await expect(raiseMachineTicket({ machineId: MACHINE, alarmCode: '', errorNumber: 4012, catalogVersion: 1, title: 't', priority: 'High', isLineStop: false }))
      .resolves.toEqual({ ticketId: TICKET, ticketNumber: 'TKT-000044', errorResolution: 'CatalogRevision', errorDefinitionId: 'd-1', errorDefinitionVersion: 2 })
  })

  it('404s a machine the backend does not return to the caller and raises nothing', async () => {
    answer = () => httpError(404)
    await expect(post({ alertType: 'disk_spool_critical', machineIdentifier: MACHINE, hostname: 'IPC-1' })).rejects.toMatchObject({ statusCode: 404 })
    expect(calls.some(c => c.url.endsWith('/tickets/machine-raised'))).toBe(false)
  })

  it('keeps a BFF-only ticket for a host the backend does not know as a machine', async () => {
    const res: any = await post({ alertType: 'disk_spool_critical', hostname: 'unknown-host-77' })
    expect(res.ticket).toMatchObject({ generated: true, storedIn: 'bff' })
    expect(calls).toHaveLength(0)
  })

  it('passes a backend refusal on and maps an unreachable backend to 502', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => { throw httpError(401) }))
    await expect(raiseMachineTicket({ machineId: MACHINE, alarmCode: 'A', title: 't', priority: 'High', isLineStop: false })).rejects.toMatchObject({ statusCode: 401 })
    vi.stubGlobal('$fetch', vi.fn(async () => { throw new Error('ECONNREFUSED') }))
    await expect(raiseMachineTicket({ machineId: MACHINE, alarmCode: 'A', title: 't', priority: 'High', isLineStop: false })).rejects.toMatchObject({ statusCode: 502 })
  })

  it('derives alarm codes from the alert type', () => {
    expect(infraAlarmCode('agent_communication_loss')).toBe('INFRA-AGENT-COMMUNICATION-LOSS')
  })
})
