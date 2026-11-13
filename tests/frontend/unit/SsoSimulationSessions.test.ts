// @vitest-environment node
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { auth } from '~~/server/utils/auth'
import { getAuthenticatedUser } from '~~/server/utils/authHelper'
import { isSsoSimulationEnabled } from '~~/server/utils/devMode'
import { useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import { openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'

/**
 * The development Azure SSO simulation issues real Better-Auth sessions (ssoSimulationPlugin.ts),
 * against the real `auth` configuration and the in-memory test database. It used to write a bare
 * `sso_...` session row with an unsigned cookie: `/api/auth/admin/*` answered 401 and sign-out
 * could not end the session.
 */
const ORIGINAL_ENV = { ...process.env }
const ADMIN_ID = 'usr-sim-admin'
const TECH_ID = 'usr-sim-tech'

/** Signs in through the simulation endpoint; returns the browser's cookie header. */
async function simulateSignIn(userId: string): Promise<{ headers: Headers; setCookie: string[] }> {
  const result = await auth.api.createSimulatedSsoSession({ body: { userId }, returnHeaders: true })
  const setCookie = result.headers.getSetCookie()
  return { headers: new Headers({ cookie: setCookie.map(c => c.split(';')[0]).join('; ') }), setCookie }
}

function h3Event(headers: Headers) {
  const raw = Object.fromEntries(headers.entries())
  return { context: {}, headers, node: { req: { headers: raw, method: 'GET' }, res: {} }, path: '/' } as any
}

beforeAll(async () => {
  // The session hooks tell the backend to evict its cache; no backend in unit tests.
  vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 204 })))
  await openTestDatabase()
  await useDb().insert(hbSchema.user).values([
    { id: ADMIN_ID, name: 'Sim Admin', email: 'sim.admin@factory.test', role: 'system_admin', emailVerified: true },
    { id: TECH_ID, name: 'Sim Tech', email: 'sim.tech@factory.test', role: 'technician', emailVerified: true }
  ])
}, TEST_DATABASE_STARTUP_TIMEOUT_MS)

afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
})

describe('SSO simulation sessions are real Better-Auth sessions', () => {
  it('sets the signed, httpOnly Better-Auth session cookie', async () => {
    const { setCookie } = await simulateSignIn(TECH_ID)
    const session = setCookie.find(c => c.startsWith('better-auth.session_token='))!
    expect(session).toBeDefined()
    const value = decodeURIComponent(session.split(';')[0]!.split('=')[1]!)
    // `<token>.<HMAC signature>`; the old simulation cookie was a bare `sso_...` token
    expect(value).toMatch(/^[^.]+\..+$/)
    expect(value.startsWith('sso_')).toBe(false)
    expect(session.toLowerCase()).toContain('httponly')
  })

  it('is recognised by Better-Auth and the BFF guards', async () => {
    const { headers } = await simulateSignIn(TECH_ID)
    expect((await auth.api.getSession({ headers }))?.user.id).toBe(TECH_ID)
    delete process.env.VITEST
    delete process.env.HEIMDALL_ENABLE_DEV
    expect(await getAuthenticatedUser(h3Event(headers), true)).toMatchObject({ id: TECH_ID, role: 'technician' })
  })

  it('works with /api/auth/admin/* (used to answer 401)', async () => {
    const { headers } = await simulateSignIn(ADMIN_ID)
    const listed = await auth.api.listUsers({ headers, query: {} })
    expect(listed.users.map((u: any) => u.id)).toContain(TECH_ID)
  })

  it('ends on sign-out', async () => {
    const { headers } = await simulateSignIn(TECH_ID)
    await auth.api.signOut({ headers })
    expect(await auth.api.getSession({ headers })).toBeNull()
  })

  it('is not reachable over HTTP (server-only endpoint)', async () => {
    const response = await auth.handler(new Request('http://localhost:3000/api/auth/sso-simulation/session', {
      method: 'POST',
      headers: { 'content-type': 'application/json', origin: 'http://localhost:3000' },
      body: JSON.stringify({ userId: ADMIN_ID })
    }))
    expect(response.status).toBe(404)
  })

  it('is refused under NODE_ENV=production and without explicit dev mode', async () => {
    process.env.NODE_ENV = 'production'
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    expect(isSsoSimulationEnabled()).toBe(false)
    await expect(auth.api.createSimulatedSsoSession({ body: { userId: TECH_ID } })).rejects.toMatchObject({ status: 'FORBIDDEN' })

    process.env.NODE_ENV = 'development'
    delete process.env.HEIMDALL_ENABLE_DEV
    delete process.env.VITEST
    expect(isSsoSimulationEnabled()).toBe(false)
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    expect(isSsoSimulationEnabled()).toBe(true)
  })

  it('refuses suspended accounts', async () => {
    await useDb().insert(hbSchema.user).values({ id: 'usr-sim-banned', name: 'Banned', email: 'banned@factory.test', banned: true })
    await expect(auth.api.createSimulatedSsoSession({ body: { userId: 'usr-sim-banned' } })).rejects.toMatchObject({ status: 'FORBIDDEN' })
  })
})
