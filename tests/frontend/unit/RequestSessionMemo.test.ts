import { describe, it, expect, vi } from 'vitest'

// One session lookup per request (review ssr-bff 4.4): the API guard, requireUser and the backend headers used
// to query the session table separately (three times for a ticket request).
const state = vi.hoisted(() => ({
  getSession: vi.fn(async () => ({
    user: { id: 'u-1', name: 'Eng', email: 'eng@factory.test', role: 'engineer' },
    session: { token: 'session-token', activeOrganizationId: 'org-1' }
  }))
}))
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: state.getSession } } }))

import { requestSession } from '~~/server/utils/requestSession'
import { backendAuthHeaders, sessionOrganizationId } from '~~/server/utils/backendProxy'
import { getAuthenticatedUser } from '~~/server/utils/authHelper'
import apiAuth from '~~/server/middleware/03.apiAuth'

function event(headers: Record<string, string> = { cookie: 'better-auth.session_token=session-token.sig' }) {
  return {
    path: '/api/tickets',
    method: 'GET',
    context: {},
    headers: new Headers(headers),
    node: { req: { url: '/api/tickets', headers, method: 'GET', socket: { remoteAddress: '10.0.0.5' } }, res: { setHeader: () => {} } }
  } as any
}

describe('requestSession', () => {
  it('looks the session up once for the guard, the user and the backend headers of one request', async () => {
    const e = event()
    await apiAuth(e)
    const [user, headers, org] = await Promise.all([getAuthenticatedUser(e, true), backendAuthHeaders(e), sessionOrganizationId(e)])
    expect(user.id).toBe('u-1')
    expect(headers.Authorization).toBe('Bearer session-token')
    expect(headers['X-Organization-Id']).toBeUndefined()
    expect(org).toBe('org-1')
    expect(state.getSession).toHaveBeenCalledTimes(1)
  })

  it('looks up again for another request', async () => {
    await requestSession(event())
    await requestSession(event())
    expect(state.getSession).toHaveBeenCalledTimes(2)
  })

  it('does not query without a session credential', async () => {
    expect(await requestSession(event({}))).toBeNull()
    expect(state.getSession).not.toHaveBeenCalled()
  })

  it('is null when the lookup fails, and the raw token goes to the backend without an organisation', async () => {
    state.getSession.mockImplementationOnce(async () => { throw new Error('db down') })
    const e = event()
    expect(await requestSession(e)).toBeNull()
    const headers = await backendAuthHeaders(e)
    expect(headers.Authorization).toBe('Bearer session-token')
    expect(headers['X-Organization-Id']).toBeUndefined()
  })
})

describe('requestSession and suspended users (security review r10 B-2)', () => {
  it('reads a session of a banned user as no session, an expired ban not', async () => {
    state.getSession.mockImplementationOnce(async () => ({
      user: { id: 'u-b', name: 'B', email: 'b@factory.test', role: 'engineer', banned: true, banExpires: null } as any,
      session: { token: 'banned-token', activeOrganizationId: 'org-1' }
    }))
    expect(await requestSession(event())).toBeNull()
    state.getSession.mockImplementationOnce(async () => ({
      user: { id: 'u-b', name: 'B', email: 'b@factory.test', role: 'engineer', banned: true, banExpires: new Date(Date.now() - 1000) } as any,
      session: { token: 'banned-token', activeOrganizationId: 'org-1' }
    }))
    expect(await requestSession(event())).not.toBeNull()
  })

  it('answers get-session for a banned user with no session', async () => {
    const { withoutBannedSession } = await import('~~/server/utils/banState')
    const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { 'content-type': 'application/json' } })
    expect(await (await withoutBannedSession(json({ user: { id: 'u', banned: true }, session: { token: 't' } }))).json()).toBeNull()
    expect(await (await withoutBannedSession(json({ user: { id: 'u', banned: false }, session: { token: 't' } }))).json()).not.toBeNull()
  })
})
