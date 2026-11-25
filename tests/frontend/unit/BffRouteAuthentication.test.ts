import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Routes that used to answer anonymous callers: they must now need a session (401) and, where they
// change shared state or expose identity data, the matching policy (403).
const state = vi.hoisted(() => ({ betterAuthUser: null as any }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.betterAuthUser ? { user: state.betterAuthUser } : null)) } }
}))

import mfaPolicyPutHandler from '~~/server/api/system/mfa-policy.put'
import copiaKeyGetHandler from '~~/server/api/user/copia-key.get'
import copiaKeyPostHandler from '~~/server/api/user/copia-key.post'
import teamsOooPostHandler from '~~/server/api/integrations/teams/ooo.post'
import dispatchHandler from '~~/server/api/telemetry/dispatch'
import telemetryConfigHandler from '~~/server/api/telemetry/config'
import telemetryTemplatesHandler from '~~/server/api/telemetry/templates'

const ORIGINAL_ENV = { ...process.env }

function event(withSession: boolean, method = 'POST', body: unknown = {}, query = '') {
  const headers: Record<string, string> = withSession ? { cookie: 'better-auth.session_token=real-token.signature', 'x-organization-id': 'org-evil' } : {}
  return {
    context: { params: {} },
    method,
    headers: new Headers(headers),
    node: { req: { headers, method }, res: { setHeader: () => {} } },
    path: `/${query}`,
    _requestBody: body
  } as any
}

function signedInAs(role: string, opts: { method?: string; body?: unknown; query?: string } = {}) {
  state.betterAuthUser = { id: `u-${role}`, name: 'Test', email: `${role}@factory.test`, role }
  return event(true, opts.method ?? 'POST', opts.body ?? {}, opts.query ?? '')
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

describe('policy checks on BFF-only write routes', () => {
  it('needs SystemAdministration to change the MFA policy', async () => {
    await expect(mfaPolicyPutHandler(signedInAs('engineer', { method: 'PUT', body: { enabled: false } }))).rejects.toMatchObject({ statusCode: 403 })
  })
})

describe('routes bound to the caller\'s own account', () => {
  it('copia-key refuses another user id and acts on the session user', async () => {
    await expect(copiaKeyGetHandler(signedInAs('engineer', { method: 'GET', query: '?userId=someone-else' }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(copiaKeyPostHandler(signedInAs('engineer', { body: { userId: 'someone-else', action: 'clear' } }))).rejects.toMatchObject({ statusCode: 403 })
    expect(((await copiaKeyGetHandler(signedInAs('engineer', { method: 'GET' }))) as any).hasKey).toBe(false)
  })

  it('teams out-of-office: own status, or anyone\'s with DelegationManagement', async () => {
    await expect(teamsOooPostHandler(signedInAs('technician', { body: { userId: 'someone-else', isOutOfOffice: true } }))).rejects.toMatchObject({ statusCode: 403 })
    expect(((await teamsOooPostHandler(signedInAs('technician', { body: { userId: 'u-technician', isOutOfOffice: true } }))) as any).statuses).toBeDefined()
    expect(((await teamsOooPostHandler(signedInAs('group_leader', { body: { userId: 'someone-else', isOutOfOffice: false } }))) as any).statuses).toBeDefined()
  })
})

/** Minimal stand-in for Nitro's global `$fetch` (ofetch) over the given fetch double. */
function stubBackend(fetchMock: (...args: any[]) => Promise<Response>) {
  vi.stubGlobal('fetch', fetchMock)
  vi.stubGlobal('$fetch', async (url: string, opts: { method?: string; headers?: HeadersInit; body?: unknown } = {}) => {
    const res = await fetchMock(url, {
      method: opts.method ?? 'GET',
      headers: opts.headers,
      body: opts.body === undefined ? undefined : JSON.stringify(opts.body)
    })
    const data = await res.json().catch(() => null)
    if (!res.ok) throw Object.assign(new Error(`HTTP ${res.status}`), { response: res, statusCode: res.status, data })
    return data
  })
}

describe('backend calls run as the caller', () => {
  it('telemetry/dispatch sends the session bearer and organisation, no client signature, and keeps the backend 503', async () => {
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ message: 'Command signing is unavailable' }), { status: 503, headers: { 'content-type': 'application/json' } }))
    stubBackend(fetchMock)
    const e = signedInAs('engineer', { body: { clientPcId: 'pc-1', config: { a: 1 }, signature: 'forged' } })
    await expect(dispatchHandler(e)).rejects.toMatchObject({ statusCode: 503 })
    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit]
    expect(String(url)).toContain('/api/v1/AgentCommand/pc-1/update-config')
    const headers = new Headers(init.headers)
    expect(headers.get('authorization')).toBe('Bearer real-token')
    expect(headers.get('x-organization-id')).toBeNull()
    expect(headers.get('cookie')).toBeNull()
    expect(JSON.parse(String(init.body))).toEqual({ config: { a: 1 } })
  })

  it('telemetry/config reads the backend setting with the session bearer', async () => {
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ valueJson: '{"x":1}' }), { status: 200, headers: { 'content-type': 'application/json' } }))
    stubBackend(fetchMock)
    expect(await telemetryConfigHandler(signedInAs('system_admin', { method: 'GET' }))).toEqual({ x: 1 })
    const [, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit]
    expect(new Headers(init.headers).get('authorization')).toBe('Bearer real-token')
  })

  it('telemetry/templates answers an empty list when the backend refuses, and stores a PUT body as valueJson', async () => {
    const refused = vi.fn(async () => new Response(JSON.stringify({ message: 'Forbidden' }), { status: 403, headers: { 'content-type': 'application/json' } }))
    stubBackend(refused)
    expect(await telemetryTemplatesHandler(signedInAs('engineer', { method: 'GET' }))).toEqual([])

    const stored = vi.fn(async () => new Response(JSON.stringify({ valueJson: '[]' }), { status: 200, headers: { 'content-type': 'application/json' } }))
    stubBackend(stored)
    expect(await telemetryTemplatesHandler(signedInAs('system_admin', { method: 'PUT', body: { id: 't-1' } }))).toEqual({ success: true, res: { valueJson: '[]' } })
    const [url, init] = stored.mock.calls[0] as unknown as [string, RequestInit]
    expect(url).toMatch(/\/api\/v1\/SystemSettings\/TelemetryTemplates$/)
    expect(init.method).toBe('PUT')
    expect(JSON.parse(String(init.body))).toEqual({ valueJson: '{"id":"t-1"}' })
  })
})
