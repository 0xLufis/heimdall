// @vitest-environment node
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createServer, request, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'

/**
 * Security review r8 L1: the session guard (03.apiAuth) decided on a `new URL()`-normalised path while the router
 * matches h3's `event.path`, so `/api/organizations/%2e%2e/invitations` reached `organizations/[id]/invitations`
 * while the guard saw the public `/api/invitations`. Now 01.requestPath refuses such paths with 400 before routing,
 * and 02 / 03 decide on the routed path. Real HTTP requests: a WHATWG `Request` would normalise the URL itself.
 */
const state = vi.hoisted(() => ({ session: null as any }))
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => state.session) } } }))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import { createApp, createRouter, defineEventHandler, toNodeListener } from 'h3'
import requestPath from '~~/server/middleware/01.requestPath'
import moduleGating from '~~/server/middleware/02.moduleGating'
import apiAuth, { isPublicApiPath } from '~~/server/middleware/03.apiAuth'
import { unsafeRoutedPathReason } from '~~/server/utils/requestPath'

const ORIGINAL_ENV = { ...process.env }
let bff: Server
let port = 0
const reached: string[] = []

beforeEach(async () => {
  reached.length = 0
  state.session = null
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.HEIMDALL_MODULE_INVENTORY = 'false'
  const router = createRouter()
  router.use('/api/organizations/:id/invitations', defineEventHandler((e) => { reached.push(`invitations:${e.context.params?.id}`); return { ok: true } }))
  router.use('/api/invitations/:token', defineEventHandler(() => { reached.push('public-invitation'); return { ok: true } }))
  router.use('/api/tickets/**', defineEventHandler(() => { reached.push('tickets'); return { ok: true } }))
  router.use('/api/v1/certificatemanagement/ocsp/**', defineEventHandler(() => { reached.push('ocsp'); return { ok: true } }))
  const app = createApp()
  app.use(requestPath)
  app.use(moduleGating)
  app.use(apiAuth)
  app.use(router)
  bff = createServer(toNodeListener(app))
  await new Promise<void>(r => bff.listen(0, '127.0.0.1', () => r()))
  port = (bff.address() as AddressInfo).port
})

afterEach(async () => {
  process.env = { ...ORIGINAL_ENV }
  bff.closeAllConnections()
  await new Promise(r => bff.close(() => r(null)))
})

function get(path: string): Promise<number> {
  return new Promise((resolve, reject) => {
    const req = request({ host: '127.0.0.1', port, method: 'GET', path, headers: { host: 'heimdall.test' } }, (res) => {
      res.resume()
      res.on('end', () => resolve(res.statusCode || 0))
    })
    req.on('error', reject)
    req.end()
  })
}

describe('API request paths: guard and router decide on the same path', () => {
  it.each([
    '/api/organizations/%2e%2e/invitations',
    '/api/organizations/%2E%2e/invitations',
    '/api/organizations/../invitations',
    '/api/organizations/x/./invitations',
    '/api/organizations/x%2f..%2f/invitations',
    '/api/tickets/x\\..\\..\\inventory/parts',
    '/api/tickets/a%5cb',
    '/api/tickets/%E0%A4%A',
    '/hubs/maintenance/%2e%2e/negotiate'
  ])('refuses %s with 400 before any route or guard runs', async (path) => {
    expect(await get(path)).toBe(400)
    expect(reached).toEqual([])
  })

  it('still answers an anonymous caller 401 on a guarded route and lets the public ones through', async () => {
    expect(await get('/api/organizations/org-1/invitations')).toBe(401)
    expect(await get('/api/invitations/abc')).toBe(200)
    expect(reached).toEqual(['public-invitation'])
  })

  it('keeps the encoded slash an OCSP GET request needs (RFC 6960 A.1)', async () => {
    expect(await get('/api/v1/certificatemanagement/ocsp/MEow%2FAbC%3D')).toBe(200)
    expect(reached).toEqual(['ocsp'])
  })

  it('gates modules on the routed path', async () => {
    // inventory is disabled (HEIMDALL_MODULE_INVENTORY=false); a dot segment cannot move a path into or out of it.
    expect(await get('/api/inventory/parts')).toBe(503)
    expect(await get('/api/tickets/%2e%2e/inventory/parts')).toBe(400)
  })

  it('never treats an unsafe path as public, whatever its prefix', () => {
    expect(isPublicApiPath('/api/terminal/../tickets')).toBe(false)
    expect(isPublicApiPath('/api/invitations/../organizations/x/invitations')).toBe(false)
    expect(isPublicApiPath('/api/terminal/ticket')).toBe(true)
    expect(unsafeRoutedPathReason('/api/tickets/abc/comments')).toBeNull()
  })

  it('decides on a path of thousands of slashes in linear time (no `/\\/+$/` backtracking before sign-in, r10 D-1)', () => {
    const started = performance.now()
    expect(isPublicApiPath(`/api/invitations${'/'.repeat(16_000)}x`)).toBe(true)
    expect(isPublicApiPath(`/api/tickets${'/'.repeat(16_000)}x`)).toBe(false)
    expect(isPublicApiPath('/api/terminal/ticket///')).toBe(true)
    expect(performance.now() - started).toBeLessThan(100)
  })
})
