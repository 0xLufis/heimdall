import { describe, it, expect, vi, beforeAll, beforeEach, afterEach } from 'vitest'

// The MFA routes must act on the session user only; a body/query userId cannot redirect them.
const state = vi.hoisted(() => ({ betterAuthUser: null as any, body: {} as any, query: {} as any }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.betterAuthUser ? { user: state.betterAuthUser } : null)) } }
}))
import challengeHandler from '~~/server/api/user/mfa/challenge.post'
import verifyHandler from '~~/server/api/user/mfa/verify.post'
import setupHandler from '~~/server/api/user/mfa/setup.post'
import stateHandler from '~~/server/api/user/mfa/index.get'
import disableHandler from '~~/server/api/user/mfa/disable.post'
import backupCodesHandler from '~~/server/api/user/mfa/backup-codes.post'
import { generateTotpCode, disableUserMfa, getUserMfaState } from '~~/server/utils/userMfaStore'
import { useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import { openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'

const ORIGINAL_ENV = { ...process.env }

function event(withSession: boolean) {
  const headers: Record<string, string> = withSession ? { cookie: 'better-auth.session_token=real-token.signature' } : {}
  // h3's readBody takes `_requestBody`; getQuery parses `path`. Both are read from `state` at creation.
  const qs = new URLSearchParams(state.query).toString()
  return {
    context: { params: {} },
    method: 'POST',
    headers: new Headers(headers),
    node: { req: { headers, method: 'POST' }, res: {} },
    path: qs ? `/?${qs}` : '/',
    _requestBody: state.body
  } as any
}

function signedInAs(id: string) {
  state.betterAuthUser = { id, name: 'Test', email: `${id}@factory.test`, role: 'technician' }
  return event(true)
}

// Enrollments are rows of auth.mfa_enrollment (in-memory test database), keyed to existing users.
beforeAll(async () => {
  await openTestDatabase()
  await useDb().insert(hbSchema.user).values([
    { id: 'mfa-alice', name: 'Alice', email: 'mfa-alice@factory.test' },
    { id: 'mfa-bob', name: 'Bob', email: 'mfa-bob@factory.test' }
  ])
}, TEST_DATABASE_STARTUP_TIMEOUT_MS)

beforeEach(async () => {
  state.betterAuthUser = null
  state.body = {}
  state.query = {}
  // Outside explicit dev mode: no synthetic administrator for anonymous callers.
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.NODE_ENV = 'development'
  await disableUserMfa('mfa-alice')
  await disableUserMfa('mfa-bob')
})

afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
})

async function enroll(id: string) {
  state.body = {}
  const setup: any = await setupHandler(signedInAs(id))
  state.body = { code: generateTotpCode(setup.secret) }
  await verifyHandler(signedInAs(id))
  return setup.secret as string
}

describe('/api/user/mfa/*: session user only', () => {
  it('answers 401 without a session on every route', async () => {
    state.body = { userId: 'mfa-alice', code: '123456' }
    state.query = { userId: 'mfa-alice' }
    for (const handler of [challengeHandler, verifyHandler, setupHandler, stateHandler, disableHandler, backupCodesHandler]) {
      await expect((handler as any)(event(false))).rejects.toMatchObject({ statusCode: 401 })
    }
  })

  it('rejects a body or query userId that names another account with 403', async () => {
    await enroll('mfa-bob')
    state.body = { userId: 'mfa-bob', code: '000000' }
    state.query = { userId: 'mfa-bob' }
    for (const handler of [challengeHandler, verifyHandler, setupHandler, stateHandler, disableHandler, backupCodesHandler]) {
      await expect((handler as any)(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 403 })
    }
    // Bob's enrollment is untouched
    expect((await getUserMfaState('mfa-bob')).enabled).toBe(true)
  })

  it('accepts a matching userId and acts on the session user', async () => {
    const secret = await enroll('mfa-alice')
    // The enrolment consumed the current time step; the next step's code is still within the drift.
    state.body = { userId: 'mfa-alice', code: generateTotpCode(secret, 1) }
    const res: any = await challengeHandler(signedInAs('mfa-alice'))
    expect(res.success).toBe(true)
    state.query = {}
    expect(((await stateHandler(signedInAs('mfa-alice'))) as any).enabled).toBe(true)
  })

  it('refuses a challenge for an unenrolled user, whatever 6-character code is sent', async () => {
    for (const code of ['123456', 'abcdef', '000000']) {
      state.body = { code }
      await expect(challengeHandler(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 400 })
    }
  })

  it('does not accept 123456 for an enrolled user', async () => {
    const secret = await enroll('mfa-alice')
    const valid = [-1, 0, 1].map(w => generateTotpCode(secret, w))
    if (!valid.includes('123456')) {
      state.body = { code: '123456' }
      await expect(challengeHandler(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 400 })
    }
  })

  it('labels the authenticator entry with the session e-mail, not a client value', async () => {
    state.body = { email: 'attacker@evil.test' }
    const setup: any = await setupHandler(signedInAs('mfa-alice'))
    expect(setup.otpauthUrl).toContain(encodeURIComponent('mfa-alice@factory.test'))
    expect(setup.otpauthUrl).not.toContain('evil')
  })

  it('refuses a TOTP code a second time (replay)', async () => {
    const secret = await enroll('mfa-alice')
    state.body = { code: generateTotpCode(secret, 1) }
    expect(((await challengeHandler(signedInAs('mfa-alice'))) as any).success).toBe(true)
    await expect(challengeHandler(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('shows backup codes only when they are issued', async () => {
    await enroll('mfa-alice')
    state.body = {}
    const listed: any = await backupCodesHandler(signedInAs('mfa-alice'))
    expect(listed.backupCodes).toEqual([])
    expect(listed.backupCodesRemaining).toBe(10)
    state.body = { action: 'regenerate' }
    const regenerated: any = await backupCodesHandler(signedInAs('mfa-alice'))
    expect(regenerated.backupCodes).toHaveLength(10)
  })
})
