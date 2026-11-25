import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// POST /api/terminal/ticket: the backend is the only store of kiosk tickets.
const state = vi.hoisted(() => ({ session: null as any }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => state.session) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import handler from '~~/server/api/terminal/ticket.post'
import { terminalTicketDescription, workstationTicketRequest } from '~~/server/utils/terminalTickets'
import { listCachedTickets, resetTicketsStore, SYSTEM_TICKET_SCOPE } from '~~/server/utils/ticketsStore'

const ORIGINAL_ENV = { ...process.env }
const TOKEN = 'ws-op10-7f3e9c2a1b4d5e6f'
const PC = '9c0f6a1e-1111-4a6b-8c7d-9e0f1a2b3c4d'
const BACKEND_TICKET = {
  id: '0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d',
  ticketNumber: 'TKT-20261113-0001',
  title: '[ERR-MECH-02] Mechanical issue reported from terminal',
  status: 'Open',
  priority: 'High',
  machineId: '10101010-1010-1010-1010-101010101010',
  organizationId: 'org-plant-a',
  originatorType: 'TerminalKiosk',
  createdAt: '2026-11-13T08:00:00Z'
}

let calls: Array<{ url: string; opts: any }> = []
let answer: (url: string) => any = () => BACKEND_TICKET

function post(body: Record<string, unknown>, extraHeaders: Record<string, string> = {}) {
  // What the kiosk page sends: a JSON body from its own origin.
  const headers = { 'content-type': 'application/json', ...extraHeaders }
  return handler({
    method: 'POST',
    context: {},
    headers: new Headers(headers),
    node: { req: { method: 'POST', url: '/api/terminal/ticket', headers }, res: {} },
    path: '/api/terminal/ticket',
    _requestBody: JSON.stringify(body)
  } as any)
}

beforeEach(() => {
  resetTicketsStore()
  calls = []
  answer = () => BACKEND_TICKET
  state.session = null
  delete process.env.HEIMDALL_ENABLE_DEV
  delete process.env.HEIMDALL_TRUST_CLIENT_CERT_HEADER
  process.env.NODE_ENV = 'development'
  process.env.BACKEND_API_URL = 'http://backend.test'
  process.env.HEIMDALL_BFF_SERVICE_KEY = 'svc-key-0123456789abcdef0123456789abcdef'
  process.env.HEIMDALL_TERMINAL_TOKENS = `${TOKEN}@${PC}:STATION-OP10-01`
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
    calls.push({ url, opts })
    const res = answer(url)
    if (res instanceof Error) throw res
    return res
  }))
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

describe('kiosk tickets from a workstation', () => {
  it('creates a token kiosk\'s ticket in the backend with the service key and its bound ClientPc, once', async () => {
    const res: any = await post({ stationId: 'STATION-OP10-01', token: TOKEN, errorCode: 'ERR-MECH-02', category: 'Mechanical', isLineStop: false })

    expect(calls).toHaveLength(1)
    expect(calls[0]!.url).toBe('http://backend.test/api/v1/terminal/tickets')
    expect(calls[0]!.opts.headers).toEqual({ 'X-Heimdall-Service-Key': 'svc-key-0123456789abcdef0123456789abcdef' })
    expect(calls[0]!.opts.body).toMatchObject({ clientPcId: PC, stationId: 'STATION-OP10-01', errorCode: 'ERR-MECH-02', isLineStop: false })
    expect(calls[0]!.opts.body.certificatePem).toBeUndefined()
    expect(res).toMatchObject({ success: true, ticketId: BACKEND_TICKET.id, ticketNumber: BACKEND_TICKET.ticketNumber })

    // One ticket, the backend's, cached in its organisation for the kiosk list (no BFF-local duplicate).
    const cached = listCachedTickets(SYSTEM_TICKET_SCOPE)
    expect(cached.map(t => t.id)).toEqual([BACKEND_TICKET.id])
    expect(cached[0]!.organizationId).toBe('org-plant-a')
  })

  it('refuses a station the token is not bound to before calling the backend', async () => {
    await expect(post({ stationId: 'STATION-OP20-01', token: TOKEN })).rejects.toMatchObject({ statusCode: 403 })
    expect(calls).toHaveLength(0)
  })

  it('passes a backend refusal through and keeps nothing locally', async () => {
    answer = () => Object.assign(new Error('forbidden'), { response: { status: 403 }, data: { message: 'The station is not bound to this workstation.' } })
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    await expect(post({ stationId: 'STATION-OP10-01', token: TOKEN })).rejects.toMatchObject({ statusCode: 403 })
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE)).toHaveLength(0)
  })

  it('reports a refused service key on ticket creation as a server configuration error (review terminal-17)', async () => {
    answer = () => Object.assign(new Error('401'), { statusCode: 401, response: { status: 401 }, data: { code: 3001, codeName: 'InvalidCredentials' } })
    vi.spyOn(console, 'error').mockImplementation(() => {})
    await expect(post({ stationId: 'STATION-OP10-01', token: TOKEN })).rejects.toMatchObject({ statusCode: 500 })
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE)).toHaveLength(0)
  })

  it('answers 502 when the backend is unreachable instead of filing a local ticket', async () => {
    answer = () => new Error('ECONNREFUSED')
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    await expect(post({ stationId: 'STATION-OP10-01', token: TOKEN })).rejects.toMatchObject({ statusCode: 502 })
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE)).toHaveLength(0)
  })

  it('sends the operator\'s note to the backend together with the preset text (review terminal-01)', async () => {
    await post({
      stationId: 'STATION-OP10-01', token: TOKEN, errorCode: 'ERR-MECH-02', isLineStop: true,
      description: 'Part jammed in pneumatic feeder track or indexing nest stalled.', operatorNote: '  jam at nest 3, left side '
    })
    expect(calls[0]!.opts.body.description).toBe('Part jammed in pneumatic feeder track or indexing nest stalled.\n\nOperator note: jam at nest 3, left side')
  })

  it('keeps an explicit "Line Stop: NO" on a Critical ticket (review terminal-02)', async () => {
    await post({ stationId: 'STATION-OP10-01', token: TOKEN, errorCode: 'ERR-SAFETY-01', priority: 'Critical', isLineStop: false })
    expect(calls[0]!.opts.body).toMatchObject({ priority: 'Critical', isLineStop: false })
    await post({ stationId: 'STATION-OP10-01', token: TOKEN, errorCode: 'ERR-THERM-03', priority: 'High', isLineStop: true })
    expect(calls[1]!.opts.body).toMatchObject({ priority: 'High', isLineStop: true })
    // A request that does not say keeps the old default: Critical means a line stop.
    await post({ stationId: 'STATION-OP10-01', token: TOKEN, errorCode: 'ERR-SAFETY-01', priority: 'Critical' })
    expect(calls[2]!.opts.body).toMatchObject({ priority: 'Critical', isLineStop: true })
    await post({ stationId: 'STATION-OP10-01', token: TOKEN, errorCode: 'ERR-QUAL-04', priority: 'Medium' })
    expect(calls[3]!.opts.body).toMatchObject({ isLineStop: false })
  })

  it('builds the description from the preset text, the note, or both', () => {
    expect(terminalTicketDescription('Preset', 'note')).toBe('Preset\n\nOperator note: note')
    expect(terminalTicketDescription('Preset', '   ')).toBe('Preset')
    expect(terminalTicketDescription(undefined, 'note')).toBe('Operator note: note')
    expect(terminalTicketDescription('', undefined)).toBeUndefined()
    expect(terminalTicketDescription(42, { text: 'x' })).toBeUndefined()
  })

  it('accepts the station by id or by the pinned identifier and sends the backend the key that passed (review terminal-10)', async () => {
    const GUID = '10101010-0000-4000-8000-0000000000aa'
    await post({ stationId: GUID, stationKey: 'STATION-OP10-01', token: TOKEN, errorCode: 'ERR-MECH-02', isLineStop: false })
    expect(calls[0]!.opts.body.stationId).toBe('STATION-OP10-01')
    // Not a way around the pin: a key the token is not bound to is never forwarded.
    await post({ stationId: '20202020-0000-4000-8000-0000000000bb', stationKey: 'STATION-OP10-01', token: TOKEN, errorCode: 'ERR-MECH-02', isLineStop: false })
    expect(calls[1]!.opts.body.stationId).toBe('STATION-OP10-01')
    await expect(post({ stationId: GUID, stationKey: 'STATION-OP20-01', token: TOKEN })).rejects.toMatchObject({ statusCode: 403 })
    expect(calls).toHaveLength(2)
  })

  it('passes the kiosk\'s Idempotency-Key on, and refuses a malformed one before the backend (review terminal-20)', async () => {
    await post({ stationId: 'STATION-OP10-01', token: TOKEN, isLineStop: false }, { 'idempotency-key': 'b0c4d3e2-0000-4000-8000-000000000001' })
    expect(calls[0]!.opts.headers).toMatchObject({ 'Idempotency-Key': 'b0c4d3e2-0000-4000-8000-000000000001' })
    await post({ stationId: 'STATION-OP10-01', token: TOKEN, isLineStop: false })
    expect(calls[1]!.opts.headers).not.toHaveProperty('Idempotency-Key')
    for (const bad of ['x'.repeat(129), 'schlüssel', '']) {
      await expect(post({ stationId: 'STATION-OP10-01', token: TOKEN }, { 'idempotency-key': bad })).rejects.toMatchObject({ statusCode: 400 })
    }
    expect(calls).toHaveLength(2)
  })

  it('says a ticket may have been created when the backend gave no answer, and was not created when it was never reached (review terminal-20)', async () => {
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    const timeout = Object.assign(new Error('[POST] "http://backend.test/api/v1/terminal/tickets": <no response> The operation was aborted due to timeout'), {
      name: 'FetchError', cause: Object.assign(new Error('The operation was aborted due to timeout'), { name: 'TimeoutError' })
    })
    answer = () => timeout
    await expect(post({ stationId: 'STATION-OP10-01', token: TOKEN })).rejects.toMatchObject({ statusCode: 504, statusMessage: expect.stringContaining('may have been created') })
    answer = () => Object.assign(new Error('500'), { statusCode: 500, response: { status: 500 } })
    await expect(post({ stationId: 'STATION-OP10-01', token: TOKEN })).rejects.toMatchObject({ statusCode: 502, statusMessage: expect.stringContaining('may have been created') })
    answer = () => Object.assign(new Error('fetch failed'), { name: 'FetchError', cause: Object.assign(new TypeError('fetch failed'), { cause: { code: 'ECONNREFUSED' } }) })
    await expect(post({ stationId: 'STATION-OP10-01', token: TOKEN })).rejects.toMatchObject({ statusCode: 502, statusMessage: expect.stringContaining('was not created') })
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE)).toHaveLength(0)
  })

  it('a repeated dispatch the backend is still processing (409) may have created a ticket, not a refusal (kiosk-idempotent-409)', async () => {
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    // The backend waited 3 s for the first request with this key, then answered 409 DuplicateEntity.
    const inFlight = () => Object.assign(new Error('409'), {
      statusCode: 409, response: { status: 409 },
      data: { code: 2005, codeName: 'DuplicateEntity', message: 'An entity with the specified identifier already exists.', details: 'A request with this Idempotency-Key is still being processed; check the ticket list before sending it again.' }
    })
    answer = inFlight
    const key = { 'idempotency-key': 'b0c4d3e2-0000-4000-8000-000000000009' }
    const refused = await post({ stationId: 'STATION-OP10-01', token: TOKEN }, key).catch(e => e)
    expect(refused).toMatchObject({ statusCode: 409, statusMessage: 'This dispatch was already sent and may have created a ticket. Check Active Dispatches before dispatching again.' })
    expect(refused.data).toEqual({ mayHaveBeenCreated: true })
    // The operator's session path the same.
    state.session = { user: { id: 'op-1', name: 'Olga Operator', role: 'operator' }, session: { token: 'sess-token', activeOrganizationId: 'org-plant-a' } }
    answer = (url) => url.endsWith('/api/v1/tickets') ? inFlight() : BACKEND_TICKET
    await expect(post({ stationId: '4e5f0a1b-2c3d-4a6b-8c7d-9e0f1a2b3c4d', errorCode: 'ERR-MECH-02' }, { ...key, cookie: 'better-auth.session_token=sess-token.sig' }))
      .rejects.toMatchObject({ statusCode: 409, statusMessage: expect.stringContaining('Check Active Dispatches'), data: { mayHaveBeenCreated: true } })
    state.session = null
    // The other "may have been created" answers carry the same mark; a refusal does not.
    answer = () => Object.assign(new Error('500'), { statusCode: 500, response: { status: 500 } })
    await expect(post({ stationId: 'STATION-OP10-01', token: TOKEN }, key)).rejects.toMatchObject({ statusCode: 502, data: { mayHaveBeenCreated: true } })
    answer = () => Object.assign(new Error('403'), { statusCode: 403, response: { status: 403 }, data: { message: 'Station not bound.' } })
    const plain = await post({ stationId: 'STATION-OP10-01', token: TOKEN }, key).catch(e => e)
    expect(plain).toMatchObject({ statusCode: 403, statusMessage: 'Station not bound.' })
    expect(plain.data).toBeUndefined()
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE)).toHaveLength(0)
  })

  it('identifies a certificate kiosk by its certificate, a token kiosk by its ClientPc', () => {
    const fields = { stationId: 'OP10', isLineStop: true }
    expect(workstationTicketRequest({ certificatePem: 'PEM', clientPcId: PC }, fields)).toEqual({ certificatePem: 'PEM', ...fields })
    expect(workstationTicketRequest({ clientPcId: PC }, fields)).toEqual({ clientPcId: PC, ...fields })
  })
})

describe('kiosk tickets only from the kiosk page (review terminal-14)', () => {
  const ticket = { stationId: 'STATION-OP10-01', token: TOKEN, errorCode: 'ERR-SAFETY-01', priority: 'Critical', isLineStop: true }

  it('refuses a form post (what a cross-site HTML form sends) before reading or forwarding anything', async () => {
    for (const contentType of ['application/x-www-form-urlencoded', 'multipart/form-data; boundary=x', 'text/plain', '']) {
      await expect(post(ticket, { 'content-type': contentType })).rejects.toMatchObject({ statusCode: 415 })
    }
    expect(calls).toHaveLength(0)
  })

  it('refuses a request a browser marks as cross-site or same-site, and one from another origin', async () => {
    for (const site of ['cross-site', 'same-site']) {
      await expect(post(ticket, { 'sec-fetch-site': site })).rejects.toMatchObject({ statusCode: 403 })
    }
    await expect(post(ticket, { host: 'heimdall.plant.local', origin: 'https://attacker.example' })).rejects.toMatchObject({ statusCode: 403 })
    await expect(post(ticket, { host: 'heimdall.plant.local', origin: 'null' })).rejects.toMatchObject({ statusCode: 403 })
    expect(calls).toHaveLength(0)
  })

  it('accepts the kiosk page\'s own requests and non-browser clients', async () => {
    await post(ticket, { 'sec-fetch-site': 'same-origin', origin: 'https://heimdall.plant.local', host: 'heimdall.plant.local' })
    await post(ticket, { host: 'heimdall.plant.local', origin: 'https://heimdall.plant.local' })
    await post(ticket, { 'content-type': 'application/json; charset=utf-8' })
    expect(calls.map(c => c.url)).toEqual(Array(3).fill('http://backend.test/api/v1/terminal/tickets'))
  })
})

describe('kiosk ticket bodies are capped (review terminal-15; streamed bodies: TerminalTicketBodyLimit.test.ts)', () => {
  const big = (bytes: number) => ({ stationId: 'STATION-OP10-01', errorCode: 'ERR-MECH-02', description: 'x'.repeat(bytes) })

  it('refuses a declared body over 16 kB before reading it, authenticated or not', async () => {
    await expect(post(big(10), { 'x-terminal-token': TOKEN, 'content-length': String(64 * 1024 * 1024) })).rejects.toMatchObject({ statusCode: 413 })
    await expect(post(big(10), { 'content-length': String(64 * 1024 * 1024) })).rejects.toMatchObject({ statusCode: 413 })
    expect(calls).toHaveLength(0)
  })

  it('refuses a body over 16 kB that names no length, and still takes a token in the body as older pages send it', async () => {
    await expect(post({ ...big(17 * 1024), token: TOKEN })).rejects.toMatchObject({ statusCode: 413 })
    expect(calls).toHaveLength(0)
    await post({ ...big(100), token: TOKEN, isLineStop: false })
    expect(calls.map(c => c.url)).toEqual(['http://backend.test/api/v1/terminal/tickets'])
  })

  it('answers 401 without credentials and 400 for a body that is not a JSON object', async () => {
    await expect(post(big(10))).rejects.toMatchObject({ statusCode: 401 })
    await expect(post([1, 2] as any, { 'x-terminal-token': TOKEN })).rejects.toMatchObject({ statusCode: 400 })
    expect(calls).toHaveLength(0)
  })
})

describe('kiosk tickets from an operator session', () => {
  it('creates the ticket as the operator, without the service key, once', async () => {
    state.session = { user: { id: 'op-1', name: 'Olga Operator', role: 'operator' }, session: { token: 'sess-token', activeOrganizationId: 'org-plant-a' } }
    const res: any = await post({ stationId: 'STATION-OP10-01', errorCode: 'ERR-MECH-02' }, { cookie: 'better-auth.session_token=sess-token.sig' })

    const writes = calls.filter(c => c.opts?.method === 'POST')
    expect(writes.map(c => c.url)).toEqual(['http://backend.test/api/v1/tickets'])
    expect(writes[0]!.opts.headers).toEqual({ Authorization: 'Bearer sess-token', 'X-Organization-Id': 'org-plant-a' })
    expect(writes[0]!.opts.body).toMatchObject({ alarmCode: 'ERR-MECH-02', tags: expect.stringContaining('TerminalKiosk') })
    expect(res.ticketId).toBe(BACKEND_TICKET.id)
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE)).toHaveLength(1)
  })

  it('creates a Critical ticket the operator marked "Line Stop: NO" without a line stop (review terminal-02)', async () => {
    state.session = { user: { id: 'op-1', name: 'Olga Operator', role: 'operator' }, session: { token: 'sess-token', activeOrganizationId: 'org-plant-a' } }
    await post({ stationId: 'STATION-OP10-01', errorCode: 'ERR-COMM-05', priority: 'Critical', isLineStop: false }, { cookie: 'better-auth.session_token=sess-token.sig' })
    const write = calls.find(c => c.opts?.method === 'POST')!
    expect(write.opts.body).toMatchObject({ priority: 'Critical', isLineStop: false, lineStopDurationMinutes: null })
  })

  it('links a ticket opened by a custom identifier to the station the backend resolves for the operator (review terminal-10)', async () => {
    state.session = { user: { id: 'op-1', name: 'Olga Operator', role: 'operator' }, session: { token: 'sess-token', activeOrganizationId: 'org-plant-a' } }
    const GUID = '4e5f0a1b-2c3d-4a6b-8c7d-9e0f1a2b3c4d'
    answer = (url) => url.includes('/api/v1/machine/') ? { id: GUID, customIdentifier: 'NV-L1-OP010' } : BACKEND_TICKET
    await post({ stationId: 'NV-L1-OP010', errorCode: 'ERR-MECH-02' }, { cookie: 'better-auth.session_token=sess-token.sig' })
    expect(calls[0]!.url).toBe('http://backend.test/api/v1/machine/NV-L1-OP010')
    expect(calls[0]!.opts.headers).toEqual({ Authorization: 'Bearer sess-token', 'X-Organization-Id': 'org-plant-a' })
    const write = calls.find(c => c.opts?.method === 'POST')!
    expect(write.opts.body.machineId).toBe(GUID)
  })

  it('takes the station id the page sends without a lookup', async () => {
    state.session = { user: { id: 'op-1', name: 'Olga Operator', role: 'operator' }, session: { token: 'sess-token', activeOrganizationId: 'org-plant-a' } }
    const GUID = '4e5f0a1b-2c3d-4a6b-8c7d-9e0f1a2b3c4d'
    const res: any = await post({ stationId: GUID, stationKey: 'NV-L1-OP010', errorCode: 'ERR-MECH-02' }, { cookie: 'better-auth.session_token=sess-token.sig' })
    expect(calls.map(c => c.url)).toEqual(['http://backend.test/api/v1/tickets'])
    expect(calls[0]!.opts.body.machineId).toBe(GUID)
    expect(res.stationName).toBe('NV-L1-OP010')
  })

  it('refuses (400) instead of creating a ticket without a station when the backend does not know it', async () => {
    state.session = { user: { id: 'op-1', name: 'Olga Operator', role: 'operator' }, session: { token: 'sess-token', activeOrganizationId: 'org-plant-a' } }
    answer = (url) => url.includes('/api/v1/machine/') ? Object.assign(new Error('404'), { statusCode: 404 }) : BACKEND_TICKET
    await expect(post({ stationId: 'NV-L1-OP999', errorCode: 'ERR-MECH-02' }, { cookie: 'better-auth.session_token=sess-token.sig' }))
      .rejects.toMatchObject({ statusCode: 400 })
    expect(calls.filter(c => c.opts?.method === 'POST')).toHaveLength(0)
    // Backend unreachable during the lookup: 502, nothing created either.
    answer = (url) => url.includes('/api/v1/machine/') ? new Error('ECONNREFUSED') : BACKEND_TICKET
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    await expect(post({ stationId: 'NV-L1-OP999', errorCode: 'ERR-MECH-02' }, { cookie: 'better-auth.session_token=sess-token.sig' }))
      .rejects.toMatchObject({ statusCode: 502 })
    expect(calls.filter(c => c.opts?.method === 'POST')).toHaveLength(0)
  })

  it('passes the Idempotency-Key on to the operator\'s ticket creation too (review terminal-20)', async () => {
    state.session = { user: { id: 'op-1', name: 'Olga Operator', role: 'operator' }, session: { token: 'sess-token', activeOrganizationId: 'org-plant-a' } }
    await post({ stationId: '4e5f0a1b-2c3d-4a6b-8c7d-9e0f1a2b3c4d', errorCode: 'ERR-MECH-02' }, { cookie: 'better-auth.session_token=sess-token.sig', 'idempotency-key': 'k-1' })
    const write = calls.find(c => c.opts?.method === 'POST')!
    expect(write.opts.headers).toEqual({ Authorization: 'Bearer sess-token', 'X-Organization-Id': 'org-plant-a', 'Idempotency-Key': 'k-1' })
  })

  it('keeps the operator\'s note in the ticket it creates as the operator (review terminal-01)', async () => {
    state.session = { user: { id: 'op-1', name: 'Olga Operator', role: 'operator' }, session: { token: 'sess-token', activeOrganizationId: 'org-plant-a' } }
    await post({ stationId: 'STATION-OP10-01', errorCode: 'ERR-MECH-02', description: 'Preset text.', operatorNote: 'jam at nest 3' }, { cookie: 'better-auth.session_token=sess-token.sig' })
    const write = calls.find(c => c.opts?.method === 'POST')!
    expect(write.opts.body.description).toBe('Preset text.\n\nOperator note: jam at nest 3')
  })
})

// Review ssr-bff 4.1: the dev token / dev bypass used to file a BFF-local demo ticket the backend never had.
describe('kiosk tickets from a dev token (dev builds only)', () => {
  it('creates the ticket in the backend without credentials (the development administrator) and caches only that', async () => {
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    const res: any = await post({ stationId: BACKEND_TICKET.machineId, token: 'test-token', errorCode: 'ERR-MECH-02', category: 'Mechanical' })
    expect(calls.map(c => c.url)).toEqual(['http://backend.test/api/v1/tickets'])
    expect(calls[0]!.opts.headers.Authorization).toBeUndefined()
    expect(calls[0]!.opts.headers['X-Heimdall-Service-Key']).toBeUndefined()
    expect(calls[0]!.opts.body).toMatchObject({ machineId: BACKEND_TICKET.machineId })
    expect(res.ticketId).toBe(BACKEND_TICKET.id)
    expect(listCachedTickets(SYSTEM_TICKET_SCOPE).map(t => t.id)).toEqual([BACKEND_TICKET.id])
  })
})
