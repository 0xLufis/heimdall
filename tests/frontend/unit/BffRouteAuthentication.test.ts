import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Routes that used to answer anonymous callers: they must now need a session (401) and, where they
// change shared state or expose identity data, the matching policy (403).
const state = vi.hoisted(() => ({ betterAuthUser: null as any }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.betterAuthUser ? { user: state.betterAuthUser } : null)) } }
}))

import reconcileHandler from '~~/server/api/activedirectory/reconcile.post'
import mfaPolicyPutHandler from '~~/server/api/system/mfa-policy.put'
import skillsHandler from '~~/server/api/skills/[...path]'
import auditLogsHandler from '~~/server/api/analytics/audit-logs.get'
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

describe('POST /api/activedirectory/reconcile', () => {
  it('answers 401 without a session and 403 below ItAdministration', async () => {
    await expect(reconcileHandler(event(false))).rejects.toMatchObject({ statusCode: 401 })
    await expect(reconcileHandler(signedInAs('engineer'))).rejects.toMatchObject({ statusCode: 403 })
  })

  it('runs for an IT administrator on the groups and users it is sent', async () => {
    const body = {
      upstreamGroups: [{ groupName: 'Maintenance Team', members: [{ userId: 'u-1', userName: 'Real Person' }] }],
      localUsers: [{ userId: 'u-1', userName: 'Real Person', currentRole: 'Operator' }],
      forceRefresh: true
    }
    const res: any = await reconcileHandler(signedInAs('it_admin', { body }))
    expect(res.success).toBe(true)
    expect(res.policy.writeBackProhibited).toBe(true)
    expect(JSON.stringify(res.reconciliation)).not.toContain('usr-eng-001')
  })

  it('answers 400 without groups and users outside dev mode (it used to reconcile invented people)', async () => {
    await expect(reconcileHandler(signedInAs('it_admin'))).rejects.toMatchObject({ statusCode: 400 })
    await expect(reconcileHandler(signedInAs('it_admin', { body: { upstreamGroups: [] } }))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('falls back to the sample directory with dev features on', async () => {
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    const res: any = await reconcileHandler(signedInAs('it_admin', { body: { forceRefresh: true } }))
    expect(res.success).toBe(true)
  })
})

describe('policy checks on BFF-only write routes', () => {
  it('needs SystemAdministration to change the MFA policy', async () => {
    await expect(mfaPolicyPutHandler(signedInAs('engineer', { method: 'PUT', body: { enabled: false } }))).rejects.toMatchObject({ statusCode: 403 })
  })

  it('needs SkillsManagement to change the skills catalogue', async () => {
    const ev = signedInAs('technician', { body: { code: 'X', name: 'X' } })
    ev.context.params = { path: 'catalog' }
    await expect(skillsHandler(ev)).rejects.toMatchObject({ statusCode: 403 })
  })

  it('needs SystemAdministration to read the unified audit log', async () => {
    await expect(auditLogsHandler(signedInAs('technician', { method: 'GET' }))).rejects.toMatchObject({ statusCode: 403 })
    expect(Array.isArray(((await auditLogsHandler(signedInAs('system_admin', { method: 'GET' }))) as any).entries ?? [])).toBe(true)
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
