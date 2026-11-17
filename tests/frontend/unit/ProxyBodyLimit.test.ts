// @vitest-environment node
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { createServer, request, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'

// The BFF's pass-through proxies stream request bodies and cut them at a limit (413) instead of reading
// whole bodies into memory first (review remote-13): /api/proxy (proxyToBackend), the task tracker webhook
// relay (proxyToBackendAnonymous) and /hubs/*.
const state = vi.hoisted(() => ({ session: null as any }))
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => state.session) } } }))

import { createApp, createRouter, defineEventHandler, toNodeListener } from 'h3'
import { proxyToBackend, proxyToBackendAnonymous } from '~~/server/utils/backendProxy'
import { BODY_LIMITS } from '~~/server/utils/requestBodyLimit'
import hubsHandler from '~~/server/routes/hubs/[...path]'

const ORIGINAL_ENV = { ...process.env }
let backend: Server
let bff: Server
let bffPort = 0
const backendRequests: Array<{ url: string; bytes: number; complete: boolean }> = []

async function listen(server: Server): Promise<number> {
  await new Promise<void>(r => server.listen(0, '127.0.0.1', () => r()))
  return (server.address() as AddressInfo).port
}

beforeEach(async () => {
  backendRequests.length = 0
  state.session = { session: { token: 'tok-1', activeOrganizationId: 'org-1' }, user: { id: 'u-1', role: 'engineer' } }
  backend = createServer((req, res) => {
    const seen = { url: req.url || '', bytes: 0, complete: false }
    backendRequests.push(seen)
    req.on('data', (chunk: Buffer) => { seen.bytes += chunk.length })
    req.on('end', () => { seen.complete = true; res.setHeader('content-type', 'application/json'); res.end(JSON.stringify({ bytes: seen.bytes })) })
    req.on('error', () => {})
  })
  process.env.BACKEND_API_URL = `http://127.0.0.1:${await listen(backend)}`

  const router = createRouter()
  router.use('/api/proxy/**:path', defineEventHandler(e => proxyToBackend(e, 'v1', e.context.params?.path, 'Test', 1000)))
  router.use('/hook', defineEventHandler(e => proxyToBackendAnonymous(e, 'v1/integrations/task-trackers/webhooks', 'conn-1', 'Test')))
  router.use('/hubs/**:path', hubsHandler)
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

/**
 * POSTs `size` bytes in 100-byte chunks, chunked or with a declared Content-Length. `open`: the body is not
 * ended, so an oversized upload waits for the BFF's answer instead of racing its connection close.
 */
function post(path: string, size: number, opts: { declare?: number; chunked?: boolean; cookie?: string; open?: boolean } = {}): Promise<{ status: number; body: string }> {
  return new Promise((resolve, reject) => {
    const headers: Record<string, string> = { 'content-type': 'application/octet-stream' }
    if (!opts.chunked) headers['content-length'] = String(opts.declare ?? size)
    if (opts.cookie) headers.cookie = opts.cookie
    const req = request({ host: '127.0.0.1', port: bffPort, method: 'POST', path, headers }, (res) => {
      let body = ''
      res.on('data', (c) => { body += c })
      res.on('end', () => { resolve({ status: res.statusCode || 0, body }); if (opts.open) req.destroy() })
    })
    req.on('error', reject)
    const chunk = Buffer.alloc(100, 7)
    let sent = 0
    const pump = () => {
      while (sent < size) {
        const n = Math.min(100, size - sent)
        sent += n
        if (!req.write(n === 100 ? chunk : chunk.subarray(0, n))) { req.once('drain', pump); return }
      }
      if (!opts.open) req.end()
    }
    pump()
  })
}

describe('request body limits of the BFF proxies', () => {
  it('streams a body under the limit to the backend unchanged', async () => {
    expect(await post('/api/proxy/tickets', 600, { chunked: true })).toEqual({ status: 200, body: '{"bytes":600}' })
    expect(await post('/api/proxy/tickets', 1000)).toEqual({ status: 200, body: '{"bytes":1000}' })
    expect(backendRequests.map(r => r.url)).toEqual(['/api/v1/tickets', '/api/v1/tickets'])
  })

  it('refuses a declared Content-Length above the limit before reading it or calling the backend', async () => {
    const res = await post('/api/proxy/tickets', 100, { declare: 5000, open: true })
    expect(res.status).toBe(413)
    expect(backendRequests).toEqual([])
  })

  it('cuts a chunked body at the limit and answers 413, not 502', async () => {
    const res = await post('/api/proxy/tickets', 1100, { chunked: true, open: true })
    expect(res.status).toBe(413)
    expect(backendRequests.every(r => !r.complete && r.bytes <= 1000)).toBe(true)
  })

  it('limits the anonymous webhook relay to 1 MiB', async () => {
    expect(BODY_LIMITS.webhook).toBe(1024 * 1024)
    expect((await post('/hook', 1024 * 1024 + 100, { chunked: true, open: true })).status).toBe(413)
    // The 413 closes its connection (the rest of that body is never read), so a keep-alive client's next
    // request does not wait on it.
    expect((await post('/hook', 300, { chunked: true })).status).toBe(200)
  })

  it('/hubs/*: refuses a caller without a session before touching the body, and limits the body', async () => {
    delete process.env.VITEST // no Vitest dev fallback: the production guard
    delete process.env.HEIMDALL_ENABLE_DEV
    state.session = null
    expect((await post('/hubs/maintenance/negotiate', 100, { chunked: true, open: true })).status).toBe(401)
    expect(backendRequests).toEqual([])

    state.session = { session: { token: 'tok-1', activeOrganizationId: 'org-1' }, user: { id: 'u-1', role: 'engineer' } }
    expect((await post('/hubs/maintenance/negotiate', 1024 * 1024 + 100, { chunked: true, open: true, cookie: 'better-auth.session_token=tok-1.sig' })).status).toBe(413)
    expect(await post('/hubs/maintenance/negotiate', 10, { cookie: 'better-auth.session_token=tok-1.sig' })).toEqual({ status: 200, body: '{"bytes":10}' })
  })
})
