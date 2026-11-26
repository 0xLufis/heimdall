// @vitest-environment node
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createServer, request, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'

/**
 * Security review r8 C2: the BFF's own write routes call the backend with the session's bearer token, which the
 * backend's cross-site guard exempts, so they relied on SameSite=Lax alone. server/middleware/04.crossSiteRequestGuard
 * now applies the backend guard's rule to them. Real HTTP through h3 (the own origin comes from the socket and Host).
 */
const state = vi.hoisted(() => ({ sessions: new Map<string, unknown>() }))
vi.mock('~~/server/utils/auth', () => ({
  auth: {
    api: {
      getSession: vi.fn(async ({ headers }: { headers: Headers }) => {
        const token = /better-auth\.session_token=([^.;]+)/.exec(headers.get('cookie') ?? '')?.[1]
        return (token && state.sessions.get(token)) ?? null
      })
    }
  }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import { createApp, createRouter, defineEventHandler, toNodeListener } from 'h3'
import requestPath from '~~/server/middleware/01.requestPath'
import apiAuth from '~~/server/middleware/03.apiAuth'
import crossSiteGuard from '~~/server/middleware/04.crossSiteRequestGuard'
import { CROSS_SITE_EXEMPT_ROUTES, crossSiteRefusal, isCrossSiteGuardedPath } from '~~/server/utils/crossSiteRequest'

const ORIGINAL_ENV = { ...process.env }
const OWN = 'http://heimdall.plant.local:3000'
const SESSION = 'better-auth.session_token=good.sig'
let bff: Server
let port = 0
const reached: string[] = []

beforeEach(async () => {
  reached.length = 0
  state.sessions.clear()
  state.sessions.set('good', { session: { token: 'good' }, user: { id: 'u-1', role: 'engineer' } })
  // Production-like: no dev features, so a request without a session is anonymous, not the dev administrator.
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  delete process.env.HEIMDALL_TRUSTED_PROXIES
  delete process.env.ALLOWED_ORIGINS
  delete process.env.BETTER_AUTH_URL
  const router = createRouter()
  for (const route of ['/api/tickets/**', '/api/terminal/**', '/api/auth/**', '/api/v1/**', '/api/integrations/task-trackers/webhooks/**', '/admin/studio/**']) {
    router.use(route, defineEventHandler((e) => { reached.push(`${e.method} ${e.path}`); return { ok: true } }))
  }
  const app = createApp()
  app.use(requestPath)
  app.use(apiAuth)
  app.use(crossSiteGuard)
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

function send(method: string, path: string, headers: Record<string, string> = {}): Promise<{ status: number; body: string }> {
  return new Promise((resolve, reject) => {
    const body = method === 'GET' ? undefined : '{}'
    const req = request({
      host: '127.0.0.1',
      port,
      method,
      path,
      headers: { 'host': 'heimdall.plant.local:3000', 'content-type': 'application/json', ...(body ? { 'content-length': '2' } : {}), ...headers }
    }, (res) => {
      let text = ''
      res.on('data', (c) => { text += c })
      res.on('end', () => resolve({ status: res.statusCode || 0, body: text }))
    })
    req.on('error', reject)
    if (body) req.write(body)
    req.end()
  })
}

function expectRefused(res: { status: number; body: string }) {
  expect(res.status).toBe(403)
  expect(JSON.parse(res.body)).toMatchObject({ code: 3017, codeName: 'CrossSiteRequestRejected' })
}

describe('BFF cross-site request guard: cookie requests', () => {
  it('accepts Sec-Fetch-Site: same-origin, the own origin and a same-origin Referer', async () => {
    expect((await send('POST', '/api/tickets/x/reserve', { cookie: SESSION, 'sec-fetch-site': 'same-origin' })).status).toBe(200)
    expect((await send('POST', '/api/tickets/x/reserve', { cookie: SESSION, origin: OWN })).status).toBe(200)
    expect((await send('PATCH', '/api/tickets/x', { cookie: SESSION, referer: `${OWN}/dashboard/tickets` })).status).toBe(200)
    expect(reached).toHaveLength(3)
  })

  it('refuses another origin, a sibling host of the same site, Origin: null and a non-http Referer', async () => {
    expectRefused(await send('POST', '/api/tickets/x/reserve', { cookie: SESSION, origin: 'http://evil.plant.local:3000', 'sec-fetch-site': 'same-site' }))
    expectRefused(await send('DELETE', '/api/tickets/x/attachments/y', { cookie: SESSION, origin: 'https://evil.example' }))
    expectRefused(await send('POST', '/api/tickets/x/reserve', { cookie: SESSION, origin: 'null' }))
    expectRefused(await send('POST', '/api/tickets/x/reserve', { cookie: SESSION, referer: 'about:blank' }))
    // A sandboxed page sends Origin: null; Sec-Fetch-Site: cross-site does not help it.
    expectRefused(await send('POST', '/api/tickets/x/reserve', { cookie: SESSION, origin: 'null', 'sec-fetch-site': 'cross-site' }))
    expect(reached).toEqual([])
  })

  it('fails closed when a cookie request carries no browser header at all', async () => {
    expectRefused(await send('POST', '/api/tickets/x/reserve', { cookie: SESSION }))
  })

  it('leaves safe methods alone', async () => {
    expect((await send('GET', '/api/tickets/x', { cookie: SESSION, origin: 'https://evil.example' })).status).toBe(200)
  })

  it('believes X-Forwarded-Host / -Proto only from a trusted proxy, right-most value', async () => {
    // From an untrusted peer the client's X-Forwarded-Host does not make evil.example the own origin.
    expectRefused(await send('POST', '/api/tickets/x/reserve', { 'cookie': SESSION, 'origin': 'https://evil.example', 'x-forwarded-host': 'evil.example', 'x-forwarded-proto': 'https' }))
    // Behind a trusted TLS-terminating proxy the public origin is what the proxy says (it appends to the client's).
    process.env.HEIMDALL_TRUSTED_PROXIES = '127.0.0.1'
    const behindProxy = { 'cookie': SESSION, 'x-forwarded-host': 'evil.example, heimdall.example', 'x-forwarded-proto': 'https' }
    expect((await send('POST', '/api/tickets/x/reserve', { ...behindProxy, origin: 'https://heimdall.example' })).status).toBe(200)
    expectRefused(await send('POST', '/api/tickets/x/reserve', { ...behindProxy, origin: 'https://evil.example' }))
  })

  it('accepts BETTER_AUTH_URL and ALLOWED_ORIGINS as allowed origins', async () => {
    process.env.BETTER_AUTH_URL = 'https://heimdall.example/'
    process.env.ALLOWED_ORIGINS = 'https://ops.example; https://other.example:8443'
    for (const origin of ['https://heimdall.example', 'https://ops.example', 'https://other.example:8443']) {
      expect((await send('POST', '/api/tickets/x/reserve', { cookie: SESSION, origin })).status, origin).toBe(200)
    }
    expectRefused(await send('POST', '/api/tickets/x/reserve', { cookie: SESSION, origin: 'https://other.example' }))
  })

  it('guards Identity Studio writes made with its own cookie', async () => {
    expectRefused(await send('POST', '/admin/studio/api/users', { cookie: 'better_auth_studio_session=abc', origin: 'https://evil.example' }))
    expect((await send('POST', '/admin/studio/api/users', { 'cookie': 'better_auth_studio_session=abc', 'sec-fetch-site': 'same-origin' })).status).toBe(200)
  })
})

describe('BFF cross-site request guard: routes that authenticate otherwise', () => {
  it('does not guard requests without the cookie (kiosk token or certificate)', async () => {
    expect((await send('POST', '/api/terminal/ticket', { 'x-terminal-token': 'kiosk-token-0123456789', 'origin': 'https://evil.example' })).status).toBe(200)
  })

  it('guards a kiosk request that carries the session cookie', async () => {
    expectRefused(await send('POST', '/api/terminal/ticket', { 'cookie': SESSION, 'x-terminal-token': 'kiosk-token-0123456789', 'origin': 'https://evil.example' }))
  })

  it('leaves Better-Auth, the backend pass-through and webhooks to their own checks, but guards the SSO routes', async () => {
    const cross = { cookie: SESSION, origin: 'https://evil.example' }
    expect((await send('POST', '/api/auth/sign-out', cross)).status).toBe(200)
    expect((await send('POST', '/api/v1/tickets', cross)).status).toBe(200)
    expect((await send('POST', '/api/integrations/task-trackers/webhooks/abc', cross)).status).toBe(200)
    expectRefused(await send('POST', '/api/auth/sso/simulate', cross))
    for (const r of CROSS_SITE_EXEMPT_ROUTES) expect(r.reason.length, r.prefix).toBeGreaterThan(20)
  })

  it('names the guarded paths', () => {
    for (const p of ['/api/tickets', '/api/tickets/x/reserve', '/api/terminal/ticket', '/api/auth/sso/simulate', '/admin/studio', '/API/Tickets']) expect(isCrossSiteGuardedPath(p), p).toBe(true)
    for (const p of ['/api/auth/sign-in/email', '/api/v1/tickets', '/api/v1x', '/api/integrations/task-trackers/webhooks/x', '/hubs/maintenance', '/dashboard']) {
      expect(isCrossSiteGuardedPath(p), p).toBe(p === '/api/v1x')
    }
  })
})

describe('BFF cross-site request guard: dev builds with dev features on (synthetic dev administrator)', () => {
  beforeEach(() => { process.env.HEIMDALL_ENABLE_DEV = 'true' })

  it('accepts a request without any browser header (curl, tests, the e2e global setup)', async () => {
    expect((await send('POST', '/api/tickets/x/reserve')).status).toBe(200)
    expect((await send('POST', '/api/auth/sso/simulate')).status).toBe(200)
  })

  it('accepts a browser request only from an allowed origin; same-origin does not count (DNS rebinding)', async () => {
    expect((await send('POST', '/api/tickets/x/reserve', { 'origin': 'http://localhost:3000', 'sec-fetch-site': 'same-origin' })).status).toBe(200)
    expectRefused(await send('POST', '/api/tickets/x/reserve', { 'origin': OWN, 'sec-fetch-site': 'same-origin' }))
    expectRefused(await send('POST', '/api/tickets/x/reserve', { 'sec-fetch-site': 'same-origin' }))
  })

  it('judges a forged or expired session cookie by the dev-administrator rule, not as a cookie request', async () => {
    expectRefused(await send('POST', '/api/tickets/x/reserve', { 'cookie': 'better-auth.session_token=forged.sig', 'origin': OWN, 'sec-fetch-site': 'same-origin' }))
    // A real session keeps the cookie rule.
    expect((await send('POST', '/api/tickets/x/reserve', { 'cookie': SESSION, 'origin': OWN, 'sec-fetch-site': 'same-origin' })).status).toBe(200)
  })
})

describe('crossSiteRefusal (the backend rule)', () => {
  it('matches origins by scheme, host and port, default ports either way', () => {
    expect(crossSiteRefusal({ origin: 'https://h.example:443' }, 'session-cookie', 'https://h.example', [])).toBeNull()
    expect(crossSiteRefusal({ origin: 'http://h.example' }, 'session-cookie', 'https://h.example', [])).not.toBeNull()
    expect(crossSiteRefusal({ origin: 'https://H.EXAMPLE' }, 'session-cookie', 'https://h.example', [])).toBeNull()
    expect(crossSiteRefusal({ referer: 'https://h.example@evil.example/x' }, 'session-cookie', 'https://h.example', [])).not.toBeNull()
    expect(crossSiteRefusal({}, 'none', 'https://h.example', [])).toBeNull()
  })
})
