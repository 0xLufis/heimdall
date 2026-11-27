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
import { disableUserMfa, getUserMfaState, MfaError } from '~~/server/utils/userMfaStore'
import { generateTotpCode } from '~~/server/utils/totp'
import { useDb } from '~~/server/utils/db'
import { resetMfaAttemptLimits, withMfaAttemptLimit, MFA_MAX_FAILURES_PER_IP, MFA_MAX_FAILURES_PER_USER } from '~~/server/utils/mfaAttemptGuard'
import { SlidingWindowAttemptRateLimiter } from '~~/server/utils/attemptRateLimiter'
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
    node: { req: { headers, method: 'POST' }, res: { setHeader: () => {} } },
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
  resetMfaAttemptLimits()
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

/** A code that is none of the accepted TOTP windows (nor a backup code). */
function wrongCode(secret: string): string {
  const valid = new Set([-1, 0, 1, 2].map(w => generateTotpCode(secret, w)))
  for (const candidate of ['000000', '111111', '222222', '333333']) if (!valid.has(candidate)) return candidate
  throw new Error('no wrong code found')
}

describe('/api/user/mfa/*: failed-attempt limits', () => {
  it(`locks the account after ${MFA_MAX_FAILURES_PER_USER} wrong codes, even for a correct one`, async () => {
    const secret = await enroll('mfa-alice')
    state.body = { code: wrongCode(secret) }
    for (let i = 0; i < MFA_MAX_FAILURES_PER_USER; i++) {
      await expect(challengeHandler(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 400 })
    }
    state.body = { code: generateTotpCode(secret, 1) }
    await expect(challengeHandler(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 429 })
    // Another account is not affected by Alice's budget.
    const bobSecret = await enroll('mfa-bob')
    state.body = { code: generateTotpCode(bobSecret, 1) }
    expect(((await challengeHandler(signedInAs('mfa-bob'))) as any).success).toBe(true)
  })

  it('a correct code clears earlier failures', async () => {
    const secret = await enroll('mfa-alice')
    state.body = { code: wrongCode(secret) }
    for (let i = 0; i < MFA_MAX_FAILURES_PER_USER - 1; i++) {
      await expect(challengeHandler(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 400 })
    }
    state.body = { code: generateTotpCode(secret, 1) }
    expect(((await challengeHandler(signedInAs('mfa-alice'))) as any).success).toBe(true)
    state.body = { code: wrongCode(secret) }
    await expect(challengeHandler(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('counts per client behind a trusted proxy, not per proxy address', async () => {
    process.env.HEIMDALL_TRUSTED_PROXIES = '10.0.0.1'
    const viaProxy = (client: string) => {
      const headers = { 'x-forwarded-for': client }
      return { context: {}, headers: new Headers(headers), node: { req: { headers, socket: { remoteAddress: '10.0.0.1' } }, res: { setHeader: () => {} } } } as any
    }
    const wrong = async () => { throw new MfaError('Invalid code') }
    for (let i = 0; i < MFA_MAX_FAILURES_PER_IP; i++) {
      await expect(withMfaAttemptLimit(viaProxy('198.51.100.1'), `user-${i}`, wrong)).rejects.toBeInstanceOf(MfaError)
    }
    await expect(withMfaAttemptLimit(viaProxy('198.51.100.1'), 'user-fresh', async () => 'ok')).rejects.toMatchObject({ statusCode: 429 })
    // Another user behind the same proxy keeps their own budget.
    expect(await withMfaAttemptLimit(viaProxy('198.51.100.2'), 'user-other', async () => 'ok')).toBe('ok')
  })

  it('the sliding window reopens once the oldest failure expires', () => {
    const limiter = new SlidingWindowAttemptRateLimiter({ maxFailures: 2, windowMs: 1000 })
    limiter.recordFailure('k', 0)
    limiter.recordFailure('k', 500)
    expect(limiter.check('k', 600)).toEqual({ allowed: false, retryAfterSeconds: 1 })
    expect(limiter.check('k', 1000).allowed).toBe(true)
  })
})

describe('/api/user/mfa/disable: needs a current code', () => {
  it('refuses without a code and with a wrong one; MFA stays on', async () => {
    const secret = await enroll('mfa-alice')
    state.body = {}
    await expect(disableHandler(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 400 })
    state.body = { code: wrongCode(secret) }
    await expect(disableHandler(signedInAs('mfa-alice'))).rejects.toMatchObject({ statusCode: 400 })
    expect((await getUserMfaState('mfa-alice')).enabled).toBe(true)
  })

  it('disables with a current TOTP code', async () => {
    const secret = await enroll('mfa-alice')
    state.body = { code: generateTotpCode(secret, 1) }
    expect(((await disableHandler(signedInAs('mfa-alice'))) as any).enabled).toBe(false)
    expect((await getUserMfaState('mfa-alice')).enabled).toBe(false)
  })

  it('discards an unfinished enrollment without a code', async () => {
    state.body = {}
    await setupHandler(signedInAs('mfa-alice'))
    expect(((await disableHandler(signedInAs('mfa-alice'))) as any).enabled).toBe(false)
  })
})
