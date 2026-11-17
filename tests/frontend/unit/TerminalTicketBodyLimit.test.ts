// @vitest-environment node
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { createServer, request, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'

// POST /api/terminal/ticket needs no session: it authenticates from the headers, the session or the
// certificate before reading the body, and reads at most 16 kB of it (review terminal-15). Real sockets,
// so a chunked upload is streamed as from a client.
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => null) } } }))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import { createApp, createRouter, toNodeListener } from 'h3'
import handler from '~~/server/api/terminal/ticket.post'
import { BODY_LIMITS } from '~~/server/utils/requestBodyLimit'
import { resetTicketsStore } from '~~/server/utils/ticketsStore'

const ORIGINAL_ENV = { ...process.env }
const TOKEN = 'ws-op10-7f3e9c2a1b4d5e6f'
let bff: Server
let port = 0
let backendCalls: string[] = []

beforeEach(async () => {
  resetTicketsStore()
  backendCalls = []
  process.env.BACKEND_API_URL = 'http://backend.test'
  process.env.HEIMDALL_BFF_SERVICE_KEY = 'svc-key-0123456789abcdef0123456789abcdef'
  process.env.HEIMDALL_TERMINAL_TOKENS = `${TOKEN}@9c0f6a1e-1111-4a6b-8c7d-9e0f1a2b3c4d:STATION-OP10-01`
  delete process.env.HEIMDALL_ENABLE_DEV
  vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
    backendCalls.push(url)
    return { id: '0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d', ticketNumber: 'TKT-20261117-0001', title: 't', status: 'Open', priority: 'High', organizationId: 'org-a', createdAt: '2026-11-17T08:00:00Z' }
  }))
  const router = createRouter()
  router.post('/api/terminal/ticket', handler)
  const app = createApp()
  app.use(router)
  bff = createServer(toNodeListener(app))
  await new Promise<void>(r => bff.listen(0, '127.0.0.1', () => r()))
  port = (bff.address() as AddressInfo).port
})

afterEach(async () => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
  bff.closeAllConnections()
  await new Promise(r => bff.close(() => r(null)))
})

/**
 * POSTs `body` chunked (no Content-Length) in 1 kB pieces, or with `declare` as its Content-Length.
 * `open`: the body is not ended, so an oversized upload waits for the answer instead of racing the close.
 */
function post(body: string, opts: { token?: boolean; declare?: number; open?: boolean } = {}): Promise<number> {
  return new Promise((resolve, reject) => {
    const headers: Record<string, string> = { 'content-type': 'application/json' }
    if (opts.token) headers['x-terminal-token'] = TOKEN
    if (opts.declare !== undefined) headers['content-length'] = String(opts.declare)
    const req = request({ host: '127.0.0.1', port, method: 'POST', path: '/api/terminal/ticket', headers }, (res) => {
      res.resume()
      res.on('end', () => { resolve(res.statusCode || 0); if (opts.open) req.destroy() })
    })
    req.on('error', reject)
    const data = Buffer.from(body)
    let sent = 0
    const pump = () => {
      while (sent < data.length) {
        const piece = data.subarray(sent, sent + 1024)
        sent += piece.length
        if (!req.write(piece)) { req.once('drain', pump); return }
      }
      if (!opts.open) req.end()
    }
    pump()
  })
}

const ticket = (descriptionBytes: number) => JSON.stringify({ stationId: 'STATION-OP10-01', errorCode: 'ERR-MECH-02', isLineStop: false, description: 'x'.repeat(descriptionBytes) })

describe('kiosk ticket body limit over a socket', () => {
  it('takes a chunked body within the limit', async () => {
    expect(BODY_LIMITS.terminalTicket).toBe(16 * 1024)
    expect(await post(ticket(4000), { token: true })).toBe(200)
    expect(backendCalls).toEqual(['http://backend.test/api/v1/terminal/tickets'])
  })

  it('cuts a chunked body at 16 kB with 413 and calls no backend', async () => {
    expect(await post(ticket(64 * 1024), { token: true, open: true })).toBe(413)
    expect(await post(ticket(64 * 1024), { open: true })).toBe(413)
    expect(backendCalls).toEqual([])
  })

  it('refuses a declared length over the limit without reading the body', async () => {
    expect(await post('{', { declare: 512 * 1024 * 1024, open: true })).toBe(413)
    expect(backendCalls).toEqual([])
  })

  it('answers 401 to a small body without credentials', async () => {
    expect(await post(ticket(10))).toBe(401)
    expect(backendCalls).toEqual([])
  })
})
