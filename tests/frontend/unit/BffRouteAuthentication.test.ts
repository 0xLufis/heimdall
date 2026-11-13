import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Routes that used to answer anonymous callers: they must now need a session (401) and, where they
// change shared state or expose identity data, the matching policy (403).
const state = vi.hoisted(() => ({ betterAuthUser: null as any }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.betterAuthUser ? { user: state.betterAuthUser } : null)) } }
}))

import reconcileHandler from '~~/server/api/activedirectory/reconcile.post'

const ORIGINAL_ENV = { ...process.env }

function event(withSession: boolean, method = 'POST') {
  const headers: Record<string, string> = withSession ? { cookie: 'better-auth.session_token=real-token.signature' } : {}
  return {
    context: { params: {} },
    method,
    headers: new Headers(headers),
    node: { req: { headers, method }, res: { setHeader: () => {} } },
    path: '/',
    _requestBody: {}
  } as any
}

function signedInAs(role: string) {
  state.betterAuthUser = { id: `u-${role}`, name: 'Test', email: `${role}@factory.test`, role }
  return event(true)
}

beforeEach(() => {
  state.betterAuthUser = null
  // Outside explicit dev mode: no synthetic administrator for anonymous callers.
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.NODE_ENV = 'development'
  // The pseudo-IT-admin delegation is off.
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ heimdallAdminIsPseudoItAdmin: false }), { status: 200 })))
})

afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

describe('POST /api/activedirectory/reconcile', () => {
  it('answers 401 without a session and 403 below ItAdministration', async () => {
    await expect(reconcileHandler(event(false))).rejects.toMatchObject({ statusCode: 401 })
    await expect(reconcileHandler(signedInAs('engineer'))).rejects.toMatchObject({ statusCode: 403 })
  })

  it('runs for an IT administrator', async () => {
    const res: any = await reconcileHandler(signedInAs('it_admin'))
    expect(res.success).toBe(true)
    expect(res.policy.writeBackProhibited).toBe(true)
  })
})
