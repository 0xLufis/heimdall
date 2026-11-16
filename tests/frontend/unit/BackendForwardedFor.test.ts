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
  })
})
