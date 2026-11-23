// @vitest-environment node
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The BFF tells the backend which client a relayed request came from (`X-Forwarded-For`), so the
 * backend's per-caller rate limits count the client and not the BFF, and it passes a 429 on with its
 * `Retry-After` and a message the UI can show.
 */
const proxied = { calls: [] as Array<{ target: string; headers: Headers }>, answer: () => new Response('{}', { status: 200, headers: { 'content-type': 'application/json' } }) }
const session = vi.hoisted(() => ({ value: null as any }))
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => session.value) } } }))

import { clientForwardedFor, forwardedChain, forwardedForHeaders, normalizePeerAddress } from '~~/server/utils/forwardedFor'
import { backendAuthHeaders, proxyToBackend, proxyToBackendAnonymous } from '~~/server/utils/backendProxy'
import { backendFetch } from '~~/server/utils/backendFetch'
import { fetchTerminalStation } from '~~/server/utils/terminalBackend'
import { requireTerminalAuth } from '~~/server/utils/terminalAuth'
import { clearWorkstationIdentityCache } from '~~/server/utils/terminalCertAuth'
import { raiseMachineTicket } from '~~/server/utils/machineRaisedTickets'

// Self-signed fixture (validity 2026-2126), the same as in TerminalAuthHardening.test.ts; the backend validates it there.
const WORKSTATION_PEM = `-----BEGIN CERTIFICATE-----
MIIDdjCCAl6gAwIBAgIUCKO+Ske7BESvCVTnBfzXIzrlbRAwDQYJKoZIhvcNAQEL
BQAwIDEeMBwGA1UEAwwVSVBDLUwwMy1DT05WRVlPUi1NQUlOMCAXDTI2MTExMjAy
MjYyMloYDzIxMjYxMDE5MDIyNjIyWjAgMR4wHAYDVQQDDBVJUEMtTDAzLUNPTlZF
WU9SLU1BSU4wggEiMA0GCSqGSIb3DQEBAQUAA4IBDwAwggEKAoIBAQCX95eU6oad
0DLE3I2jT0T8864sBpVjt5raqH4IkjaS5Kk4ehaPkA5y/fZlc2VZc0pCdjYkWqFQ
8Oa53GXCSkrduTQLXwzaXnupJaz1dKM1wRDsOGlMJXNKLpKmqgTHkeWJH5fntevR
jAETqfCwMuBVSL3geAEZVoEjKhzXjHXynyLs+iAoJqaiIGVxMUk0b+ZzMkNI/LHd
fKG/K6T91qAiCHk9Efout5ulbBdrbNKVUH1R3E4m7xpVEkHNY4l6Cz7tQzn7Ykxk
GTrcNDJHHk7FFB0+bCRBoGuUMCKHvmUdj88X9oX5C5c/ZRIE13ThaP8IVoLoSaLC
sBcMaRtOWh3ZAgMBAAGjgaUwgaIwHQYDVR0OBBYEFIXdI4jfcZyw5/xg7YOJEN17
bXz6MB8GA1UdIwQYMBaAFIXdI4jfcZyw5/xg7YOJEN17bXz6MA8GA1UdEwEB/wQF
MAMBAf8wTwYDVR0RBEgwRoIVSVBDLUwwMy1DT05WRVlPUi1NQUlOhi11cm46aGVp
bWRhbGw6bWFjaGluZTpIVy1JUEMtTDAzLUNPTlZFWU9SLU1BSU4wDQYJKoZIhvcN
AQELBQADggEBABmHzw66ce3/NZRKHF7CU3Pe3vwF5BqxncTTPMp4TZ76c7LS+tV5
ofXHae3omphEmWE86T14p8mDbGa/JpezBR2mS4pcnsk0K8LjFmz06+9vIfiSEiny
I4Mj4P6i1K8niVleA0IvIOmqpFsN7HnU/C3UD67LiGxPYtBlxCeNu+oWlOZCX1Jc
LI7J18jNB+DhqficBrACguWaKdXC/u0dfgOChOLlE2x0nA2mslQmfGt7LigTBqNu
mplY6+d2l+xM6wynbR0OhfVs2QHZwzmBzycBzfZhfB1UleDRysoDPnFnzfwlnuPO
/DRl9e1CHE+q8VgVAM+syn2/O4Thc9Asl0E=
-----END CERTIFICATE-----`
import { fetchErrorMessage, retryAfterSeconds, tooManyRequestsMessage } from '~/utils/fetchError'

function request(options: { peer?: string | null; headers?: Record<string, string>; method?: string; url?: string } = {}) {
  const headers: Record<string, string> = { host: 'heimdall.plant.local', ...(options.headers ?? {}) }
  const responseHeaders: Record<string, unknown> = {}
  return {
    method: options.method ?? 'POST',
    context: {},
    headers: new Headers(headers),
    path: options.url ?? '/api/x',
    node: {
      req: { headers, method: options.method ?? 'POST', url: options.url ?? '/api/x', socket: options.peer === null ? undefined : { remoteAddress: options.peer ?? '203.0.113.9' } },
      res: { setHeader: (name: string, value: unknown) => { responseHeaders[name.toLowerCase()] = value }, getHeader: (name: string) => responseHeaders[name.toLowerCase()], appendHeader: (name: string, value: unknown) => { responseHeaders[name.toLowerCase()] = value }, statusCode: 200, end: () => {}, write: () => true }
    },
    responseHeaders
  } as any
}

beforeEach(() => {
  proxied.calls.length = 0
  proxied.answer = () => new Response('{}', { status: 200, headers: { 'content-type': 'application/json' } })
  session.value = null
  process.env.BACKEND_API_URL = 'http://backend:5099'
  // h3's proxyRequest sends through the global fetch: what is captured is what the backend receives.
  vi.stubGlobal('fetch', vi.fn(async (target: string, init: RequestInit) => {
    proxied.calls.push({ target: String(target), headers: new Headers(init.headers) })
    return proxied.answer()
  }))
})
afterEach(() => { vi.unstubAllGlobals() })

describe('the forwarded client address', () => {
  it('is the address of the request socket, never a header value', () => {
    expect(clientForwardedFor(request({ peer: '203.0.113.9' }))).toBe('203.0.113.9')
    expect(clientForwardedFor(request({ peer: '::ffff:10.0.0.7' }))).toBe('10.0.0.7')
    expect(clientForwardedFor(request({ peer: '2001:db8::1' }))).toBe('2001:db8::1')
    expect(normalizePeerAddress(' ::FFFF:192.0.2.1 ')).toBe('192.0.2.1')
    // No socket (internal call, test event): nothing is claimed.
    expect(clientForwardedFor(request({ peer: null }))).toBeNull()
    expect(forwardedForHeaders(request({ peer: null }))).toEqual({})
    expect(clientForwardedFor(undefined)).toBeNull()
  })

  it('keeps the received chain to its left, so an invented header never becomes the right-most entry', () => {
    // A browser claims to be 10.0.0.1: the backend's right-most untrusted entry is still the socket address.
    expect(clientForwardedFor(request({ peer: '203.0.113.9', headers: { 'x-forwarded-for': '10.0.0.1' } }))).toBe('10.0.0.1, 203.0.113.9')
    // Behind a reverse proxy: it appended the real client, the BFF appends the proxy.
    expect(clientForwardedFor(request({ peer: '172.18.0.2', headers: { 'x-forwarded-for': '198.51.100.4' } }))).toBe('198.51.100.4, 172.18.0.2')
  })

  it('drops everything in a received chain that is not an address, and all but its last entries', () => {
    expect(forwardedChain('198.51.100.4, evil\r\nX-Injected: 1, <script>, 2001:db8::2 ,')).toEqual(['198.51.100.4', '2001:db8::2'])
    expect(forwardedChain(undefined)).toEqual([])
    const long = Array.from({ length: 30 }, (_, i) => `10.0.0.${i}`).join(',')
    expect(forwardedChain(long)).toHaveLength(8)
    expect(forwardedChain(long).at(-1)).toBe('10.0.0.29')
    expect(clientForwardedFor(request({ peer: 'not an address' }))).toBeNull()
  })
})

describe('backend calls carry it', () => {
  it('anonymous relays (task tracker webhooks): the client address, no credentials', async () => {
    const event = request({ peer: '203.0.113.9', headers: { cookie: 'better-auth.session_token=t.s', authorization: 'Bearer x', 'x-forwarded-for': '10.9.9.9', 'x-hub-signature-256': 'sha256=abc' } })
    await proxyToBackendAnonymous(event, 'v1/integrations/task-trackers/webhooks', 'conn-1')
    const call = proxied.calls[0]!
    expect(call.target).toBe('http://backend:5099/api/v1/integrations/task-trackers/webhooks/conn-1')
    expect(call.headers.get('x-forwarded-for')).toBe('10.9.9.9, 203.0.113.9')
    expect(call.headers.get('cookie')).toBeNull()
    expect(call.headers.get('authorization')).toBeNull()
    // What the webhook authenticates with is still forwarded.
    expect(call.headers.get('x-hub-signature-256')).toBe('sha256=abc')
  })

  it('an anonymous relay without a known peer does not pass the client\'s own claim on', async () => {
    await proxyToBackendAnonymous(request({ peer: null, headers: { 'x-forwarded-for': '10.9.9.9' } }), 'v1/x', 'y')
    expect(proxied.calls[0]!.headers.get('x-forwarded-for')).toBeNull()
  })

  it('user-session calls: with the session bearer and organisation; nothing at all without a session', async () => {
    session.value = { session: { token: 'tok-1', activeOrganizationId: 'org-a' } }
    const signedIn = request({ peer: '203.0.113.9', headers: { cookie: 'better-auth.session_token=tok-1.sig', 'x-forwarded-for': '10.9.9.9' }, method: 'GET' })
    expect(await backendAuthHeaders(signedIn)).toEqual({ Authorization: 'Bearer tok-1', 'X-Organization-Id': 'org-a', 'X-Forwarded-For': '10.9.9.9, 203.0.113.9' })
    await proxyToBackend(signedIn, 'v1', 'alerts')
    expect(proxied.calls[0]!.headers.get('authorization')).toBe('Bearer tok-1')
    expect(proxied.calls[0]!.headers.get('x-forwarded-for')).toBe('10.9.9.9, 203.0.113.9')
    expect(proxied.calls[0]!.headers.get('cookie')).toBeNull()

    session.value = null
    expect(await backendAuthHeaders(request({ peer: '203.0.113.9' }))).toEqual({})
    // The generic proxy still names the client for a call the backend will reject.
    await proxyToBackend(request({ peer: '203.0.113.9', method: 'GET' }), 'v1', 'alerts')
    expect(proxied.calls[1]!.headers.get('x-forwarded-for')).toBe('203.0.113.9')
    expect(proxied.calls[1]!.headers.get('authorization')).toBeNull()
  })
})

describe('kiosk and service-key calls carry it too', () => {
  const KEY = 'svc-key-0123456789abcdef0123456789abcdef'
  /** What the backend would receive from the `$fetch` calls these helpers make. */
  let sent: Array<{ url: string; headers: Record<string, string>; query?: unknown; body?: unknown }>
  let answer: (url: string) => unknown
  const ENV = ['HEIMDALL_BFF_SERVICE_KEY', 'HEIMDALL_TERMINAL_TOKENS', 'HEIMDALL_TRUST_CLIENT_CERT_HEADER', 'HEIMDALL_TRUSTED_PROXIES', 'HEIMDALL_ENABLE_DEV', 'HEIMDALL_TERMINAL_DEV_BYPASS'] as const
  const saved: Record<string, string | undefined> = {}

  beforeEach(() => {
    for (const name of ENV) { saved[name] = process.env[name]; delete process.env[name] }
    process.env.HEIMDALL_BFF_SERVICE_KEY = KEY
    process.env.HEIMDALL_TERMINAL_DEV_BYPASS = 'false'
    clearWorkstationIdentityCache()
    sent = []
    answer = () => ({ valid: true, status: 'Valid', clientPcId: 'pc-9', stationKeys: ['LINE9-OP70'] })
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      sent.push({ url, headers: { ...(opts.headers ?? {}) }, query: opts.query, body: opts.body })
      return answer(url)
    }))
  })
  afterEach(() => {
    for (const name of ENV) { if (saved[name] === undefined) delete process.env[name]; else process.env[name] = saved[name] }
  })

  it('the kiosk station lookup: the kiosk\'s socket address, whatever header the kiosk sent', async () => {
    answer = () => ({ id: 'station-1', name: 'OP70', workstationId: 'pc-9', recentTickets: [] })
    await fetchTerminalStation(request({ peer: '10.20.0.31', method: 'GET' }), { clientPcId: 'pc-9' }, 'LINE9-OP70')
    expect(sent[0]).toMatchObject({
      url: 'http://backend:5099/api/v1/terminal/stations/LINE9-OP70',
      headers: { 'X-Forwarded-For': '10.20.0.31', 'X-Heimdall-Service-Key': KEY },
      query: { clientPcId: 'pc-9' }
    })

    // A kiosk (or whoever sits at it) inventing the header only adds entries to the left of its own address.
    await fetchTerminalStation(request({ peer: '10.20.0.31', method: 'GET', headers: { 'x-forwarded-for': '127.0.0.1, 10.9.9.9' } }), { clientPcId: 'pc-9' }, 'LINE9-OP70')
    expect(sent[1]!.headers['X-Forwarded-For']).toBe('127.0.0.1, 10.9.9.9, 10.20.0.31')
    expect(sent[1]!.headers['X-Forwarded-For']!.split(', ').at(-1)).toBe('10.20.0.31')

    // No request at hand (or one without a socket): nothing is claimed, and never the client's own header.
    await fetchTerminalStation(null, { clientPcId: 'pc-9' }, 'LINE9-OP70')
    await fetchTerminalStation(request({ peer: null, headers: { 'x-forwarded-for': '198.51.100.1' } }), { clientPcId: 'pc-9' }, 'LINE9-OP70')
    expect(sent[2]!.headers).toEqual({ 'X-Heimdall-Service-Key': KEY })
    expect(sent[3]!.headers).toEqual({ 'X-Heimdall-Service-Key': KEY })
  })

  it('a token kiosk\'s workstation-identity call (bound stations)', async () => {
    process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-op70-0123456789abcdef@pc-9'
    const auth = await requireTerminalAuth(request({ peer: '10.20.0.31', method: 'GET', headers: { 'x-terminal-token': 'ws-op70-0123456789abcdef', 'x-forwarded-for': '10.0.0.1' } }))
    expect(auth).toMatchObject({ method: 'workstation-token', clientPcId: 'pc-9', allowedStations: ['line9-op70'] })
    expect(sent).toHaveLength(1)
    expect(sent[0]).toMatchObject({
      url: 'http://backend:5099/api/v1/pki/workstation-identity',
      headers: { 'X-Forwarded-For': '10.0.0.1, 10.20.0.31', 'X-Heimdall-Service-Key': KEY },
      body: { clientPcId: 'pc-9' }
    })
  })

  it('a certificate kiosk\'s workstation-identity call: the chain the TLS proxy received, then the proxy', async () => {
    process.env.HEIMDALL_TRUST_CLIENT_CERT_HEADER = 'true'
    process.env.HEIMDALL_TRUSTED_PROXIES = '10.0.5.0/24'
    // The proxy (10.0.5.2, the socket peer) appended the kiosk it terminated TLS for; the backend, which
    // lists the proxy and the BFF as trusted, counts 10.20.0.44.
    const auth = await requireTerminalAuth(request({
      peer: '10.0.5.2', method: 'GET',
      headers: { 'x-client-cert': encodeURIComponent(WORKSTATION_PEM), 'x-forwarded-for': 'not-an-address, 10.20.0.44' }
    }))
    expect(auth).toMatchObject({ method: 'client-certificate', clientPcId: 'pc-9' })
    expect(sent).toHaveLength(1)
    expect(sent[0]!.url).toBe('http://backend:5099/api/v1/pki/workstation-identity')
    expect(sent[0]!.headers).toEqual({ 'X-Forwarded-For': '10.20.0.44, 10.0.5.2', 'X-Heimdall-Service-Key': KEY })
    expect(sent[0]!.body).toMatchObject({ certificatePem: expect.stringContaining('BEGIN CERTIFICATE') })
  })

  it('a rate-limited kiosk lookup reaches the kiosk as 429 with Retry-After, not as "station not found" or 503', async () => {
    const limited = () => { throw Object.assign(new Error('429'), { response: { status: 429, headers: new Headers({ 'retry-after': '37' }) }, data: { message: 'Too many refused station lookups from this address.' } }) }
    answer = limited
    const station = request({ peer: '10.20.0.31', method: 'GET' })
    await expect(fetchTerminalStation(station, { clientPcId: 'pc-9' }, 'LINE9-OP70')).rejects.toMatchObject({ statusCode: 429, statusMessage: 'Too many refused station lookups from this address.' })
    expect(station.responseHeaders['retry-after']).toBe('37')

    process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-op70-0123456789abcdef@pc-9'
    const identity = request({ peer: '10.20.0.31', method: 'GET', headers: { 'x-terminal-token': 'ws-op70-0123456789abcdef' } })
    await expect(requireTerminalAuth(identity)).rejects.toMatchObject({ statusCode: 429 })
    expect(identity.responseHeaders['retry-after']).toBe('37')

    // Any other failure is unchanged: unreachable is null (cache fallback) / 503.
    answer = () => { throw new Error('ECONNREFUSED') }
    expect(await fetchTerminalStation(request({ peer: '10.20.0.31' }), { clientPcId: 'pc-9' }, 'LINE9-OP70')).toBeNull()
    await expect(requireTerminalAuth(request({ peer: '10.20.0.31', headers: { 'x-terminal-token': 'ws-op70-0123456789abcdef' } }))).rejects.toMatchObject({ statusCode: 503 })
  })

  it('a machine ticket raised for a request (alert evaluation)', async () => {
    answer = () => ({ ticketId: '7b1f0c7e-0000-4000-8000-000000000001', ticketNumber: 'TKT-000051' })
    const ticket = { machineId: 'm-1', alarmCode: 'A', title: 't', priority: 'High' as const, isLineStop: false }
    await raiseMachineTicket(ticket, request({ peer: '203.0.113.9', headers: { 'x-forwarded-for': '10.0.0.1' } }))
    expect(sent[0]).toMatchObject({ url: 'http://backend:5099/api/v1/tickets/machine-raised', headers: { 'X-Forwarded-For': '10.0.0.1, 203.0.113.9', 'X-Heimdall-Service-Key': KEY } })
    // Raised outside a request: the service key alone.
    await raiseMachineTicket(ticket)
    expect(sent[1]!.headers).toEqual({ 'X-Heimdall-Service-Key': KEY })
  })
})

describe('a rate-limited answer reaches the user as one', () => {
  it('the proxy passes the backend\'s 429 and Retry-After through', async () => {
    proxied.answer = () => new Response(JSON.stringify({ code: 3016, codeName: 'RateLimited', message: 'Too many requests. Retry after 12 s.' }), { status: 429, headers: { 'content-type': 'application/json', 'retry-after': '12' } })
    const event = request({ peer: '203.0.113.9', method: 'GET' })
    await proxyToBackend(event, 'v1', 'alerts')
    expect(event.node.res.statusCode).toBe(429)
    expect(event.responseHeaders['retry-after']).toBe('12')
  })

  it('backendFetch relays the 429 with Retry-After and the backend\'s message', async () => {
    session.value = { session: { token: 'tok-1', activeOrganizationId: 'org-a' } }
    const fetchMock = vi.fn(async () => { throw Object.assign(new Error('429'), { statusCode: 429, response: { status: 429, headers: new Headers({ 'retry-after': '12' }) }, data: { code: 3016, codeName: 'RateLimited', message: 'Too many requests. Retry after 12 s.' } }) })
    vi.stubGlobal('$fetch', fetchMock)
    const event = request({ peer: '203.0.113.9', headers: { cookie: 'better-auth.session_token=tok-1.sig' }, method: 'GET' })
    await expect(backendFetch(event, 'tickets')).rejects.toMatchObject({ statusCode: 429, statusMessage: 'Too many requests. Retry after 12 s.' })
    expect(event.responseHeaders['retry-after']).toBe('12')
    expect((fetchMock.mock.calls[0] as any[])[1].headers['X-Forwarded-For']).toBe('203.0.113.9')
  })

  it('the UI words a 429 as "too many requests" with the wait, whatever fallback the screen passes', () => {
    const limited = { statusCode: 429, response: { status: 429, headers: new Headers({ 'retry-after': '12' }) }, data: { message: 'Too many requests. Retry after 12 s.' } }
    expect(retryAfterSeconds(limited)).toBe(12)
    expect(fetchErrorMessage(limited, 'The plugins could not be loaded.')).toBe('Too many requests. Try again in 12 s.')
    // No header (a proxy stripped it) and no body: still not the screen's generic failure.
    expect(fetchErrorMessage({ response: { status: 429 } }, 'The plugins could not be loaded.')).toBe('Too many requests. Try again in a moment.')
    expect(tooManyRequestsMessage({ statusCode: 429, response: { headers: new Headers({ 'retry-after': 'soon' }) } })).toBe('Too many requests. Try again in a moment.')
    // Other failures are worded as before.
    expect(fetchErrorMessage({ statusCode: 403, data: { message: 'No.' } }, 'fallback')).toBe('No.')
    expect(fetchErrorMessage({}, 'fallback')).toBe('fallback')
    // A body over the BFF limit names the limit, not just the status text.
    expect(fetchErrorMessage({ statusCode: 413, data: { statusMessage: 'Payload Too Large', message: 'The request body is larger than 1048576 bytes.' } }, 'fallback')).toBe('The request body is larger than 1048576 bytes.')
  })
})
