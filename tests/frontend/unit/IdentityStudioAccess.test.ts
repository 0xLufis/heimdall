// @vitest-environment node
import { afterAll, beforeAll, describe, expect, it, vi } from 'vitest'
import { createServer, request, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'

/**
 * Security review r10 E1: Identity Studio (better-auth-studio at /admin/studio) let every GET through, its session
 * listings returned the raw session tokens (which the backend accepts as a bearer), its own password sign-in had no
 * ban, MFA or rate-limit check and told a right password (403) from a wrong one (401), and its cookie outlived bans.
 * Real HTTP through the real Studio handler and Studio's own router, on the in-memory test database. The Heimdall
 * session (the main app's Better-Auth cookie) is stood in for by `x-test-session: <user id>`.
 */
vi.mock('~~/server/utils/requestSession', () => ({
  requestSession: async (event: any) => {
    const id = event?.node?.req?.headers?.['x-test-session']
    return id ? { session: { token: `t-${id}` }, user: { id } } : null
  }
}))

import { createApp, createRouter, toNodeListener } from 'h3'
import { hashPassword } from 'better-auth/crypto'
import { createStudioSession, encryptSession } from '~~/node_modules/better-auth-studio/dist/utils/session.js'
import { createStudioRouteHandler } from '~~/server/utils/studioHandler'
import requestBodyLimit from '~~/server/middleware/05.requestBodyLimit'
import { useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import { openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'

const SECRET = process.env.BETTER_AUTH_SECRET || 'heimdall-default-dev-secret-key-32-chars-min-security'
const ROOT_TOKEN = 'root-raw-session-token-0123456789'
let server: Server
let port = 0

/** A cookie as better-auth-studio's own sign-in issues it (the old way into Studio). */
const studioCookie = (id: string, role: string) =>
  `better_auth_studio_session=${encryptSession(createStudioSession({ id, email: `${id}@factory.test`, name: id, role }), SECRET)}`

function call(method: string, path: string, options: { session?: string; cookie?: string; body?: unknown; accept?: string; chunked?: boolean } = {}) {
  return new Promise<{ status: number; body: string; headers: Record<string, unknown> }>((resolve, reject) => {
    const payload = options.body === undefined ? undefined : JSON.stringify(options.body)
    const req = request({
      host: '127.0.0.1',
      port,
      method,
      path: `/admin/studio${path}`,
      headers: {
        accept: options.accept ?? 'application/json',
        ...(options.session ? { 'x-test-session': options.session } : {}),
        ...(options.cookie ? { cookie: options.cookie } : {}),
        ...(payload ? { 'content-type': 'application/json', ...(options.chunked ? {} : { 'content-length': Buffer.byteLength(payload) }) } : {})
      }
    }, (res) => {
      const chunks: Buffer[] = []
      res.on('data', c => chunks.push(c))
      res.on('end', () => resolve({ status: res.statusCode ?? 0, body: Buffer.concat(chunks).toString('utf8'), headers: res.headers }))
    })
    req.on('error', reject)
    if (payload) req.write(payload)
    req.end()
  })
}

beforeAll(async () => {
  await openTestDatabase()
  const db = useDb()
  await db.insert(hbSchema.user).values([
    { id: 'sa-root', name: 'Root', email: 'sa-root@factory.test', role: 'system_admin' },
    { id: 'sa-it', name: 'IT', email: 'sa-it@factory.test', role: 'it_admin' },
    { id: 'sa-banned', name: 'Banned', email: 'sa-banned@factory.test', role: 'system_admin', banned: true },
    { id: 'sa-tech', name: 'Tech', email: 'sa-tech@factory.test', role: 'technician' }
  ])
  await db.insert(hbSchema.session).values({ id: 'sa-root-session', token: ROOT_TOKEN, userId: 'sa-root', expiresAt: new Date(Date.now() + 3_600_000), updatedAt: new Date() })
  await db.insert(hbSchema.account).values({
    id: 'sa-tech-credential', accountId: 'sa-tech', providerId: 'credential', userId: 'sa-tech',
    password: await hashPassword('Right-Password-123'), createdAt: new Date(), updatedAt: new Date()
  })
  const router = createRouter()
  const handler = createStudioRouteHandler()
  router.use('/admin/studio', handler)
  router.use('/admin/studio/**', handler)
  const app = createApp()
  app.use(requestBodyLimit)
  app.use(router)
  server = createServer(toNodeListener(app))
  await new Promise<void>(r => server.listen(0, '127.0.0.1', () => r()))
  port = (server.address() as AddressInfo).port
  // Studio's API router is imported on the first API request: pay that here, not in a test's budget.
  await call('GET', '/api/health', { session: 'sa-root' })
}, TEST_DATABASE_STARTUP_TIMEOUT_MS)

afterAll(async () => {
  await new Promise<void>(r => server.close(() => r()))
})

describe('Identity Studio access (security review r10 E1)', () => {
  it('refuses a tenant IT administrator every read, even with a Studio cookie', async () => {
    const res = await call('GET', '/api/users', { session: 'sa-it', cookie: studioCookie('sa-it', 'it_admin') })
    expect(res.status).toBe(403)
    expect(res.body).not.toContain('sa-root@factory.test')
  })

  it('never hands out a session token: the listing of a user\'s sessions carries none', async () => {
    const res = await call('GET', '/api/users/sa-root/sessions', { session: 'sa-root', cookie: studioCookie('sa-root', 'system_admin') })
    expect(res.status).toBe(200)
    expect(res.body).not.toContain(ROOT_TOKEN)
    const all = await call('GET', '/api/sessions', { session: 'sa-root', cookie: studioCookie('sa-root', 'system_admin') })
    expect(all.status).toBe(200)
    expect(all.body).not.toContain(ROOT_TOKEN)
    expect(all.headers['cache-control']).toBe('no-store')
  })

  it('does not take a Studio cookie without a Heimdall session', async () => {
    const res = await call('GET', '/api/users', { cookie: studioCookie('sa-root', 'system_admin') })
    expect(res.status).toBe(401)
  })

  it('refuses a suspended platform administrator at once', async () => {
    const res = await call('GET', '/api/users', { session: 'sa-banned', cookie: studioCookie('sa-banned', 'system_admin') })
    expect(res.status).toBe(403)
  })

  it('issues Studio\'s cookie for the Heimdall caller, so no Studio sign-in is needed', async () => {
    const res = await call('GET', '/api/users', { session: 'sa-root' })
    expect(res.status).toBe(200)
    expect(String(res.headers['set-cookie'])).toContain('better_auth_studio_session=')
  })

  it('answers Studio\'s own password sign-in the same for a right and a wrong password', async () => {
    const right = await call('POST', '/api/auth/sign-in', { body: { email: 'sa-tech@factory.test', password: 'Right-Password-123' } })
    const wrong = await call('POST', '/api/auth/sign-in', { body: { email: 'sa-tech@factory.test', password: 'Wrong-Password-123' } })
    const unknown = await call('POST', '/api/auth/sign-in', { body: { email: 'nobody@factory.test', password: 'Wrong-Password-123' } })
    expect(right.status).toBe(wrong.status)
    expect(right.body).toBe(wrong.body)
    expect(unknown.body).toBe(wrong.body)
    expect(right.headers['set-cookie']).toBeUndefined()
  })

  it('sends a signed-out browser to the Heimdall sign-in instead of Studio\'s own', async () => {
    const res = await call('GET', '/', { accept: 'text/html' })
    expect(res.status).toBe(302)
    expect(res.headers.location).toBe('/auth/login')
  })

  it('ends every session of a user banned in Studio (security review r10 B-2)', async () => {
    const db = useDb()
    await db.insert(hbSchema.session).values({ id: 'sa-tech-session', token: 'sa-tech-token', userId: 'sa-tech', expiresAt: new Date(Date.now() + 3_600_000), updatedAt: new Date() })
    const res = await call('POST', '/api/admin/ban-user', { session: 'sa-root', body: { userId: 'sa-tech', banReason: 'test' } })
    expect(res.status).toBe(200)
    const { eq } = await import('drizzle-orm')
    expect(await db.select().from(hbSchema.session).where(eq(hbSchema.session.userId, 'sa-tech'))).toEqual([])
  })

  it('refuses a chunked body over the route limit instead of writing without one', async () => {
    const res = await call('POST', '/api/organizations', { session: 'sa-root', chunked: true, body: { name: 'x'.repeat(2 * 1024 * 1024) } })
    expect(res.status).toBe(413)
  })

  it('keeps the tools (env writers, migrations, exports, token minting) to development builds', async () => {
    const vitest = process.env.VITEST
    delete process.env.VITEST
    try {
      const res = await call('POST', '/api/tools/password-strength', { session: 'sa-root', body: { password: 'x' } })
      expect(res.status).toBe(404)
    } finally {
      process.env.VITEST = vitest
    }
  })
})

describe('Identity Studio answers and client address', () => {
  it('replaces every secret field and URL password in an answer', async () => {
    const { scrubStudioSecrets, STUDIO_REDACTED } = await import('~~/server/utils/studioWriteGuard')
    const scrubbed = scrubStudioSecrets({
      sessions: [{ id: 's', token: 'raw', userId: 'u' }],
      accounts: [{ password: 'hash', accessToken: 'a', refreshToken: null, idToken: '' }],
      config: { secret: 'Configured', socialProviders: [{ clientId: 'id', clientSecret: 'cs' }], database: { url: 'postgres://heimdall:pw@db:5432/x' } }
    }) as any
    expect(scrubbed.sessions[0]).toEqual({ id: 's', token: STUDIO_REDACTED, userId: 'u' })
    expect(scrubbed.accounts[0]).toEqual({ password: STUDIO_REDACTED, accessToken: STUDIO_REDACTED, refreshToken: null, idToken: '' })
    expect(scrubbed.config.socialProviders[0]).toEqual({ clientId: 'id', clientSecret: STUDIO_REDACTED })
    expect(scrubbed.config.database.url).toBe('postgres://heimdall:[redacted]@db:5432/x')
  })

  it('issues a cookie Studio reads back', async () => {
    const { decryptStudioSession, encryptStudioSession } = await import('~~/server/utils/studioWriteGuard')
    expect(decryptStudioSession(encryptStudioSession({ id: 'u-1', role: 'system_admin' }, SECRET), SECRET)?.userId).toBe('u-1')
  })

  it('takes the client address from the socket, or from a trusted proxy only', async () => {
    const { trustedClientAddress } = await import('~~/server/utils/forwardedFor')
    const event = (peer: string, xff?: string) => ({ node: { req: { socket: { remoteAddress: peer }, headers: xff ? { 'x-forwarded-for': xff } : {} } } }) as any
    const before = process.env.HEIMDALL_TRUSTED_PROXIES
    try {
      delete process.env.HEIMDALL_TRUSTED_PROXIES
      expect(trustedClientAddress(event('203.0.113.9', '10.0.0.1'))).toBe('203.0.113.9')
      process.env.HEIMDALL_TRUSTED_PROXIES = '10.1.0.0/16'
      expect(trustedClientAddress(event('::ffff:10.1.0.5', '1.2.3.4, 198.51.100.7'))).toBe('198.51.100.7')
      expect(trustedClientAddress(event('10.1.0.5', '198.51.100.7, 10.1.0.9'))).toBe('198.51.100.7')
    } finally {
      if (before === undefined) delete process.env.HEIMDALL_TRUSTED_PROXIES
      else process.env.HEIMDALL_TRUSTED_PROXIES = before
    }
  })
})
