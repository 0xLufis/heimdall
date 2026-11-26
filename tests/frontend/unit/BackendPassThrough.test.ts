// @vitest-environment node
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createServer, request, type IncomingMessage, type Server, type ServerResponse } from 'node:http'
import type { AddressInfo } from 'node:net'

/**
 * The web origin's pass-through to the backend (`/api/v1/**`, server/api/v1/[...path].ts, and the SignalR HTTP legs
 * `/hubs/**`): the browser's own request goes to the backend unchanged, with the BFF's forwarding headers and no
 * credential of the BFF's, and the backend's answer comes back unchanged, so the backend's cookie validation,
 * cross-site request guard and module gate decide, exactly as behind nginx.
 */
const state = vi.hoisted(() => ({ session: null as any }))
// A signed-in session exists: the pass-through must still add nothing for it (no bearer, no organisation).
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => state.session) } } }))

import { createApp, createRouter, defineEventHandler, toNodeListener } from 'h3'
import apiV1Handler from '~~/server/api/v1/[...path]'
import { passThroughToBackend } from '~~/server/utils/backendPassThrough'
import { BACKEND_FETCH_TIMEOUT_MS } from '~~/server/utils/backendError'

const ORIGINAL_ENV = { ...process.env }

interface Seen { method: string; url: string; headers: IncomingMessage['headers']; body: string }
let backend: Server
let bff: Server
let bffPort = 0
let backendUrl = ''
const seen: Seen[] = []
let answer: (req: IncomingMessage, res: ServerResponse, body: string) => void

async function listen(server: Server): Promise<number> {
  await new Promise<void>(r => server.listen(0, '127.0.0.1', () => r()))
  return (server.address() as AddressInfo).port
}

beforeEach(async () => {
  seen.length = 0
  state.session = { session: { token: 'tok-1', activeOrganizationId: 'org-1' }, user: { id: 'u-1', role: 'engineer' } }
  answer = (_req, res, body) => {
    res.setHeader('content-type', 'application/json')
    res.end(JSON.stringify({ ok: true, bytes: body.length }))
  }
  backend = createServer((req, res) => {
    let body = ''
    req.on('data', (chunk: Buffer) => { body += chunk.toString('utf8') })
    req.on('end', () => {
      seen.push({ method: req.method || '', url: req.url || '', headers: req.headers, body })
      answer(req, res, body)
    })
  })
  backendUrl = `http://127.0.0.1:${await listen(backend)}`
  process.env.BACKEND_API_URL = backendUrl

  const router = createRouter()
  router.use('/api/v1/**:path', apiV1Handler)
  router.use('/short/**:path', defineEventHandler(e => passThroughToBackend(e, 'api/v1', e.context.params?.path, { maxBodyBytes: 1000, readTimeoutMs: 200, label: 'test' })))
  const app = createApp()
  app.use(router)
  bff = createServer(toNodeListener(app))
  bffPort = await listen(bff)
})

afterEach(async () => {
  process.env = { ...ORIGINAL_ENV }
  for (const server of [bff, backend]) server.closeAllConnections()
  await Promise.all([bff, backend].map(s => new Promise(r => s.close(() => r(null)))))
})

function send(method: string, path: string, headers: Record<string, string> = {}, body?: string | Buffer): Promise<{ status: number; headers: IncomingMessage['headers']; body: string }> {
  return new Promise((resolve, reject) => {
    // Node frames no body for a DELETE without a Content-Length: declare it (an explicit one in `headers` wins).
    const length: Record<string, string> = body !== undefined ? { 'content-length': String(Buffer.byteLength(body)) } : {}
    const req = request({ host: '127.0.0.1', port: bffPort, method, path, headers: { host: 'heimdall.plant.local:3000', ...length, ...headers } }, (res) => {
      let text = ''
      res.on('data', (c) => { text += c })
      res.on('end', () => resolve({ status: res.statusCode || 0, headers: res.headers, body: text }))
    })
    req.on('error', reject)
    if (body !== undefined) req.write(body)
    req.end()
  })
}

const BROWSER_HEADERS = {
  'cookie': 'better-auth.session_token=tok-1.sig; heimdall_locale=en',
  'origin': 'http://heimdall.plant.local:3000',
  'referer': 'http://heimdall.plant.local:3000/dashboard/tickets',
  'sec-fetch-site': 'same-origin',
  'sec-fetch-mode': 'cors',
  'sec-fetch-dest': 'empty',
  'accept': 'application/json',
  'user-agent': 'Mozilla/5.0 test'
}

describe('/api/v1 pass-through: request', () => {
  it('forwards method, path, query, cookie and the browser headers unchanged', async () => {
    const res = await send('GET', '/api/v1/tickets/page?status=Open&status=Assigned&q=a%20b', BROWSER_HEADERS)
    expect(res.status).toBe(200)
    expect(seen).toHaveLength(1)
    const req = seen[0]!
    expect(req.method).toBe('GET')
    expect(req.url).toBe('/api/v1/tickets/page?status=Open&status=Assigned&q=a%20b')
    for (const [name, value] of Object.entries(BROWSER_HEADERS)) expect(req.headers[name], name).toBe(value)
  })

  it('adds no credential of its own, even with a signed-in session', async () => {
    await send('POST', '/api/v1/tickets', { ...BROWSER_HEADERS, 'content-type': 'application/json' }, '{}')
    const headers = seen[0]!.headers
    expect(headers.authorization).toBeUndefined()
    expect(headers['x-organization-id']).toBeUndefined()
    expect(headers['x-heimdall-service-key']).toBeUndefined()
    expect(headers.cookie).toBe(BROWSER_HEADERS.cookie)
  })

  it('sets X-Forwarded-For / -Host / -Proto from what it received first-hand, replacing client-sent ones', async () => {
    await send('POST', '/api/v1/tickets', {
      ...BROWSER_HEADERS,
      'x-forwarded-host': 'evil.example',
      'x-forwarded-proto': 'https',
      'forwarded': 'for=1.2.3.4;host=evil.example',
      'x-real-ip': '1.2.3.4'
    }, '{}')
    const headers = seen[0]!.headers
    expect(headers['x-forwarded-host']).toBe('heimdall.plant.local:3000')
    expect(headers['x-forwarded-proto']).toBe('http')
    expect(headers['x-forwarded-for']).toBe('127.0.0.1')
    expect(headers.forwarded).toBeUndefined()
    expect(headers['x-real-ip']).toBeUndefined()
  })

  it('takes the scheme and host a trusted TLS proxy forwarded, the same origin the BFF guard uses (security review r9 P2)', async () => {
    // Behind a TLS proxy the BFF's own socket is http: the backend's own origin was http://host, so a browser that sends
    // no Sec-Fetch-Site (Safari before 16.4) was refused on every write.
    process.env.HEIMDALL_TRUSTED_PROXIES = '127.0.0.1'
    await send('POST', '/api/v1/tickets', {
      ...BROWSER_HEADERS,
      'x-forwarded-host': 'evil.example, heimdall.plant.example',
      'x-forwarded-proto': 'http, https'
    }, '{}')
    const headers = seen[0]!.headers
    expect(headers['x-forwarded-proto']).toBe('https')
    expect(headers['x-forwarded-host']).toBe('heimdall.plant.example')

    // Only http / https count; anything else keeps the connection's scheme.
    seen.length = 0
    await send('POST', '/api/v1/tickets', { ...BROWSER_HEADERS, 'x-forwarded-proto': 'javascript' }, '{}')
    expect(seen[0]!.headers['x-forwarded-proto']).toBe('http')
  })

  it('keeps an address chain to the left of the peer (the backend takes the right-most untrusted entry)', async () => {
    await send('GET', '/api/v1/machine', { 'x-forwarded-for': '203.0.113.7' })
    expect(seen[0]!.headers['x-forwarded-for']).toBe('203.0.113.7, 127.0.0.1')
  })

  it('never relays the headers only the BFF sends (service key, workstation certificate)', async () => {
    await send('POST', '/api/v1/terminal/tickets', { 'x-heimdall-service-key': 'guessed', 'x-heimdall-workstation-certificate': 'pem' }, '{}')
    expect(seen[0]!.headers['x-heimdall-service-key']).toBeUndefined()
    expect(seen[0]!.headers['x-heimdall-workstation-certificate']).toBeUndefined()
  })

  it('passes a caller\'s own Authorization / X-Api-Key through (bearer and API-key callers)', async () => {
    await send('GET', '/api/v1/machine', { 'authorization': 'Bearer own-token', 'x-api-key': 'k' })
    expect(seen[0]!.headers.authorization).toBe('Bearer own-token')
    expect(seen[0]!.headers['x-api-key']).toBe('k')
  })

  it('streams request bodies (PUT, PATCH, DELETE, a binary upload) unchanged', async () => {
    const binary = Buffer.alloc(200_000, 7)
    for (const method of ['PUT', 'PATCH', 'DELETE']) await send(method, '/api/v1/machine/m-1', { 'content-type': 'application/json' }, '{"a":1}')
    await send('POST', '/api/v1/machine/m-1/model', { 'content-type': 'application/octet-stream' }, binary)
    expect(seen.map(s => s.method)).toEqual(['PUT', 'PATCH', 'DELETE', 'POST'])
    expect(seen.slice(0, 3).map(s => s.body)).toEqual(['{"a":1}', '{"a":1}', '{"a":1}'])
    expect(seen[3]!.body.length).toBe(binary.length)
  })

  it('refuses an unsafe path (400) without calling the backend', async () => {
    for (const path of ['/api/v1/..%2F..%2Fhealth', '/api/v1/a/%2e%2e/b', '/api/v1/a%5Cb']) {
      expect((await send('GET', path)).status, path).toBe(400)
    }
    expect(seen).toEqual([])
  })

  it('refuses a body over the limit (413)', async () => {
    const res = await send('POST', '/short/tickets', { 'content-type': 'application/json', 'content-length': '5000' }, 'x'.repeat(5000))
    expect(res.status).toBe(413)
  })
})

describe('/api/v1 pass-through: response', () => {
  it('passes refusals through with their status, content type and body (ProblemDetails, ApiError)', async () => {
    const cases = [
      { status: 403, type: 'application/json; charset=utf-8', body: '{"code":3017,"codeName":"CrossSiteRequestRejected","message":"Cross-site request refused.","details":"origin x"}' },
      { status: 503, type: 'application/json; charset=utf-8', body: '{"code":5004,"codeName":"ModuleDisabled","message":"Module off","details":"ticketing"}' },
      { status: 400, type: 'application/problem+json', body: '{"title":"One or more validation errors occurred.","status":400,"errors":{"Name":["Required"]}}' },
      { status: 404, type: 'application/problem+json', body: '{"title":"Not Found","status":404}' },
      { status: 500, type: 'application/problem+json', body: '{"title":"An error occurred","status":500}' }
    ]
    for (const c of cases) {
      answer = (_req, res) => { res.statusCode = c.status; res.setHeader('content-type', c.type); res.end(c.body) }
      const res = await send('POST', '/api/v1/tickets', { 'content-type': 'application/json' }, '{}')
      expect(res.status, String(c.status)).toBe(c.status)
      expect(res.headers['content-type']).toBe(c.type)
      expect(res.body).toBe(c.body)
    }
  })

  it('passes a 429 Retry-After and other response headers through', async () => {
    answer = (_req, res) => { res.statusCode = 429; res.setHeader('retry-after', '12'); res.setHeader('content-disposition', 'attachment; filename="a.pem"'); res.end('') }
    const res = await send('GET', '/api/v1/certificatemanagement/root-ca')
    expect(res.status).toBe(429)
    expect(res.headers['retry-after']).toBe('12')
    expect(res.headers['content-disposition']).toBe('attachment; filename="a.pem"')
  })

  it('gives a read the BFF read limit (504), and a write none', async () => {
    expect(BACKEND_FETCH_TIMEOUT_MS).toBe(10_000)
    answer = (_req, res) => { setTimeout(() => { res.setHeader('content-type', 'application/json'); res.end('{"late":true}') }, 500) }
    const read = await send('GET', '/short/tickets')
    expect(read.status).toBe(504)
    expect(JSON.parse(read.body).statusMessage).toMatch(/did not answer within/)
    const write = await send('POST', '/short/tickets', { 'content-type': 'application/json' }, '{}')
    expect(write.status).toBe(200)
    expect(write.body).toBe('{"late":true}')
  })

  it('answers 502 without the backend address when the backend is unreachable', async () => {
    process.env.BACKEND_API_URL = 'http://127.0.0.1:1'
    const res = await send('GET', '/api/v1/tickets')
    expect(res.status).toBe(502)
    expect(res.body).not.toContain('127.0.0.1')
    expect(JSON.parse(res.body).statusMessage).toBe('The Heimdall backend is currently unavailable.')
  })
})
