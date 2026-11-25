import { describe, it, expect, vi } from 'vitest'
import { classifySessionCheck } from '~/utils/sessionCheck'

// `/api/auth/[...all]` must not turn a failed session read into "no session" (`200 null`): the route guard
// (client-only since `ssr: false`) would then send a signed-in user to the login page on a database hiccup.
const state = vi.hoisted(() => ({ handler: vi.fn() }))
vi.mock('~~/server/utils/auth', () => ({ auth: { handler: state.handler, api: { getSession: vi.fn(async () => null) } } }))

import authCatchAll from '~~/server/api/auth/[...all]'

function event(path: string, method = 'GET') {
  const headers: Record<string, string> = { host: 'localhost:3000' }
  return {
    path,
    method,
    context: {},
    headers: new Headers(headers),
    node: { req: { url: path, method, headers }, res: {} },
    web: { request: new Request(`http://localhost:3000${path}`, { method }) }
  } as any
}

describe('the route guard\'s session check', () => {
  it('is signed in only with a session and its user', () => {
    expect(classifySessionCheck({ data: { session: { id: 's' }, user: { id: 'u' } } })).toEqual({ kind: 'signed-in', user: { id: 'u' } })
    expect(classifySessionCheck({ data: null })).toEqual({ kind: 'signed-out' })
    expect(classifySessionCheck({ data: { session: null, user: { id: 'u' } } })).toEqual({ kind: 'signed-out' })
  })

  it('reads 401 / 403 as signed out and anything else as a failed check', () => {
    expect(classifySessionCheck({ error: { status: 401 } })).toEqual({ kind: 'signed-out' })
    expect(classifySessionCheck({ error: { status: 403 } })).toEqual({ kind: 'signed-out' })
    expect(classifySessionCheck({ error: { status: 503 } })).toEqual({ kind: 'failed', status: 503 })
    expect(classifySessionCheck({ error: { status: 500 } })).toEqual({ kind: 'failed', status: 500 })
    expect(classifySessionCheck({ error: {} })).toEqual({ kind: 'failed', status: undefined })
  })

  it('reads a thrown network failure as a failed check', () => {
    expect(classifySessionCheck(undefined, new TypeError('Failed to fetch'))).toEqual({ kind: 'failed', status: undefined })
    expect(classifySessionCheck(undefined, { statusCode: 401 })).toEqual({ kind: 'signed-out' })
  })
})

describe('/api/auth/get-session', () => {
  it('passes "no session" through as 200 null', async () => {
    state.handler.mockResolvedValue(new Response('null', { status: 200, headers: { 'Content-Type': 'application/json' } }))
    const res = await authCatchAll(event('/api/auth/get-session')) as Response
    expect(res.status).toBe(200)
    expect(await res.json()).toBeNull()
  })

  it('answers 503 when better-auth fails (never 200 null)', async () => {
    state.handler.mockResolvedValue(new Response('{"message":"db down"}', { status: 500 }))
    const res = await authCatchAll(event('/api/auth/get-session')) as Response
    expect(res.status).toBe(503)
    expect(res.headers.get('Retry-After')).toBe('5')
  })

  it('answers 503 when the session read throws', async () => {
    state.handler.mockImplementation(async () => { throw new Error('connect ECONNREFUSED') })
    const res = await authCatchAll(event('/api/auth/get-session')) as Response
    expect(res.status).toBe(503)
  })

  it('rethrows failures of other auth endpoints', async () => {
    state.handler.mockImplementation(async () => { throw new Error('boom') })
    await expect(authCatchAll(event('/api/auth/sign-in/email', 'POST'))).rejects.toThrow('boom')
  })

  it('reads a 401 of the active organisation as "no organisation"', async () => {
    state.handler.mockResolvedValue(new Response('{}', { status: 401 }))
    const res = await authCatchAll(event('/api/auth/organization/get-full-organization')) as Response
    expect(res.status).toBe(200)
    expect(await res.json()).toBeNull()
  })
})
