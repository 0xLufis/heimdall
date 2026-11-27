// @vitest-environment node
import { afterAll, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { createServer, request, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'

/**
 * Security review r10 B-1: Better-Auth's sign-in limit keyed on a client-chosen `X-Forwarded-For` (a new value per
 * request: unlimited guessing) or, without one, on a single bucket for everybody, and nothing limited per account.
 * Real HTTP through the real `/api/auth` route; Better-Auth itself is stood in for by a handler that records the
 * forwarded address it was given and accepts one password.
 */
const seen = vi.hoisted(() => ({ forwardedFor: [] as Array<string | null> }))
vi.mock('~~/server/utils/auth', () => ({
  auth: {
    api: { getSession: async () => null },
    handler: async (req: Request) => {
      seen.forwardedFor.push(req.headers.get('x-forwarded-for'))
      const body = await req.json().catch(() => ({}))
      const ok = body?.password === 'Right-Password-1'
      return new Response(JSON.stringify(ok ? { user: { id: 'u' } } : { code: 'INVALID_EMAIL_OR_PASSWORD', message: 'Invalid email or password' }), {
        status: ok ? 200 : 401,
        headers: { 'content-type': 'application/json' }
      })
    }
  }
}))

import { createApp, createRouter, toNodeListener } from 'h3'
import authRoute from '~~/server/api/auth/[...all]'
import { resetSignInAttemptLimits, SIGN_IN_MAX_FAILURES_PER_ACCOUNT } from '~~/server/utils/signInAttemptGuard'

let server: Server
let port = 0

function post(path: string, contentType: string, payload: string, forwardedFor?: string) {
  return new Promise<{ status: number; retryAfter?: string }>((resolve, reject) => {
    const req = request({
      host: '127.0.0.1', port, method: 'POST', path,
      headers: { 'content-type': contentType, 'content-length': Buffer.byteLength(payload), ...(forwardedFor ? { 'x-forwarded-for': forwardedFor } : {}) }
    }, (res) => {
      res.resume()
      res.on('end', () => resolve({ status: res.statusCode ?? 0, retryAfter: res.headers['retry-after'] as string | undefined }))
    })
    req.on('error', reject)
    req.end(payload)
  })
}

function signIn(email: string, password: string, forwardedFor?: string) {
  return post('/api/auth/sign-in/email', 'application/json', JSON.stringify({ email, password }), forwardedFor)
}

beforeAll(async () => {
  const router = createRouter()
  router.use('/api/auth/**', authRoute)
  const app = createApp()
  app.use(router)
  server = createServer(toNodeListener(app))
  await new Promise<void>(r => server.listen(0, '127.0.0.1', () => r()))
  port = (server.address() as AddressInfo).port
})

afterAll(async () => {
  await new Promise<void>(r => server.close(() => r()))
})

beforeEach(() => {
  resetSignInAttemptLimits()
  seen.forwardedFor.length = 0
  delete process.env.HEIMDALL_TRUSTED_PROXIES
})

describe('password sign-in limits (security review r10 B-1)', () => {
  it('gives Better-Auth the socket address, not the client\'s X-Forwarded-For', async () => {
    await signIn('a@factory.test', 'wrong', '203.0.113.77')
    await signIn('a@factory.test', 'wrong')
    expect(seen.forwardedFor).toEqual(['127.0.0.1', '127.0.0.1'])
  })

  it('takes the client from a trusted proxy only', async () => {
    process.env.HEIMDALL_TRUSTED_PROXIES = '127.0.0.1'
    await signIn('a@factory.test', 'wrong', '198.51.100.4')
    expect(seen.forwardedFor).toEqual(['198.51.100.4'])
  })

  it('locks an account after repeated wrong passwords, whatever address the client claims', async () => {
    for (let i = 0; i < SIGN_IN_MAX_FAILURES_PER_ACCOUNT; i++) {
      expect((await signIn('victim@factory.test', `guess-${i}`, `10.0.${i}.1`)).status).toBe(401)
    }
    const locked = await signIn('victim@factory.test', 'Right-Password-1', '10.9.9.9')
    expect(locked.status).toBe(429)
    expect(Number(locked.retryAfter)).toBeGreaterThan(0)
    // The same answer for an account that does not exist once its budget is spent is given by the same counter;
    // another account is not affected.
    expect((await signIn('someone.else@factory.test', 'Right-Password-1')).status).toBe(200)
  })

  it('refuses a password sign-in whose body is not JSON, which the account limit could not read', async () => {
    const form = new URLSearchParams({ email: 'victim@factory.test', password: 'guess' }).toString()
    expect((await post('/api/auth/sign-in/email', 'application/x-www-form-urlencoded', form)).status).toBe(415)
    expect((await post('/api/auth/sign-in/username', 'multipart/form-data; boundary=x', '--x--')).status).toBe(415)
    expect(seen.forwardedFor).toEqual([])
  })

  it('counts a user name sign-in against the user name, whatever e-mail the body adds', async () => {
    for (let i = 0; i < SIGN_IN_MAX_FAILURES_PER_ACCOUNT; i++) {
      const body = JSON.stringify({ username: 'victim', email: `decoy-${i}@factory.test`, password: `guess-${i}` })
      expect((await post('/api/auth/sign-in/username', 'application/json', body, `10.0.${i}.1`)).status).toBe(401)
    }
    const body = JSON.stringify({ username: 'Victim', password: 'Right-Password-1' })
    expect((await post('/api/auth/sign-in/username', 'application/json', body)).status).toBe(429)
  })
})
