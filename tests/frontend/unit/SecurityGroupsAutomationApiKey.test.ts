import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Security-group mappings and automation API keys live in the backend; the BFF only forwards.
const state = vi.hoisted(() => ({ user: null as any }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.user ? { user: state.user, session: { token: 'sess-token', activeOrganizationId: 'org-a' } } : null)) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import mappingsCreate from '~~/server/api/security-groups/mappings/index.post'
import mappingsUpdate from '~~/server/api/security-groups/mappings/[id].put'
import keysCreate from '~~/server/api/security-groups/api-keys/index.post'
import keysRevoke from '~~/server/api/security-groups/api-keys/[id].delete'
import keysTest from '~~/server/api/security-groups/api-keys/test.post'
import automationList from '~~/server/api/v1/automation/security-groups/mappings.get'
import automationUpsert from '~~/server/api/v1/automation/security-groups/mappings.post'
import automationPatch from '~~/server/api/v1/automation/security-groups/mappings/[id].patch'
import automationEvaluate from '~~/server/api/v1/automation/security-groups/evaluate.post'
import automationSync from '~~/server/api/v1/automation/security-groups/sync.post'
import automationDocs from '~~/server/api/v1/automation/security-groups/docs.get'
import { toMappingWriteDto, presentedAutomationKey } from '~~/server/utils/securityGroupBackend'

const ORIGINAL_ENV = { ...process.env }
let calls: Array<{ url: string; opts: any }> = []
let answer: any = {}

function ev(options: { method?: string; headers?: Record<string, string>; body?: unknown; params?: Record<string, string>; url?: string } = {}) {
  const headers = options.headers || {}
  const url = options.url || '/api/test'
  return {
    method: options.method || 'GET',
    context: { params: options.params || {} },
    headers: new Headers(headers),
    node: { req: { method: options.method || 'GET', url, headers }, res: {} },
    path: url,
    _requestBody: options.body === undefined ? undefined : JSON.stringify(options.body)
  } as any
}
const admin = (o: Parameters<typeof ev>[0] = {}) => {
  state.user = { id: 'u-it', email: 'it@factory.test', role: 'it_admin' }
  return ev({ ...o, headers: { cookie: 'better-auth.session_token=sess-token.sig', ...(o.headers || {}) } })
}

beforeEach(() => {
  state.user = null
  calls = []
  answer = {}
  process.env.BACKEND_API_URL = 'http://backend.test'
  delete process.env.HEIMDALL_ENABLE_DEV
  delete process.env.VITEST
  process.env.NODE_ENV = 'development'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
    calls.push({ url, opts })
    if (answer instanceof Error) throw answer
    return answer
  }))
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

describe('security-group mappings (session, IT administration)', () => {
  it('creates a mapping in the backend with the write DTO, naming the administrator as requester and approver', async () => {
    answer = { id: 'm-1' }
    await mappingsCreate(admin({ method: 'POST', body: {
      groupIdentifier: ' CN=OT ', displayName: 'OT', mappedRole: 'engineer', requestedBy: 'attacker', id: 'forged', createdAt: 'x'
    } }))
    expect(calls[0]!.url).toBe('http://backend.test/api/v1/SecurityGroupMapping')
    expect(calls[0]!.opts).toMatchObject({ method: 'POST', headers: { Authorization: 'Bearer sess-token', 'X-Organization-Id': 'org-a' } })
    expect(calls[0]!.opts.body).toMatchObject({ groupIdentifier: 'CN=OT', requestedBy: 'it@factory.test', approvedBy: 'it@factory.test', sourceSystem: 'Heimdall Web UI' })
    expect(calls[0]!.opts.body).not.toHaveProperty('id')
    expect(calls[0]!.opts.body).not.toHaveProperty('createdAt')
  })

  it('replaces a mapping by id and passes the backend refusal through', async () => {
    answer = Object.assign(new Error('forbidden'), { response: { status: 403 }, data: { message: 'Only platform administrators can change a mapping that grants platform administration.' } })
    await expect(mappingsUpdate(admin({ method: 'PUT', params: { id: 'm-1' }, body: { groupIdentifier: 'g', displayName: 'd', mappedRole: 'system_admin', isEnabled: false } })))
      .rejects.toMatchObject({ statusCode: 403 })
    expect(calls[0]!.url).toBe('http://backend.test/api/v1/SecurityGroupMapping/m-1')
    expect(calls[0]!.opts.body).toMatchObject({ isEnabled: false })
  })

  it('maps the ticketing alias ticketId to sourceTicketId and empties to null', () => {
    expect(toMappingWriteDto({ ticketId: 'CHG-1', organizationId: '  ', groupIdentifier: 'g' })).toMatchObject({ sourceTicketId: 'CHG-1', organizationId: null, identityProvider: 'EntraID', isEnabled: true })
  })
})

describe('automation API keys (session, IT administration)', () => {
  it('creates a key in the backend and returns the raw key once', async () => {
    answer = { apiKey: { id: 'k-1', name: 'SN', keyPrefix: 'hmd_auto_ab' }, rawKey: 'hmd_auto_secret' }
    const res: any = await keysCreate(admin({ method: 'POST', body: { name: ' SN ', systemType: 'ServiceNow', scopes: ['security_groups:read', 3], expiresInDays: 30 } }))
    expect(calls[0]!.url).toBe('http://backend.test/api/v1/automation-api-keys')
    expect(calls[0]!.opts.body).toEqual({ name: 'SN', description: null, systemType: 'ServiceNow', scopes: ['security_groups:read'], organizationId: null, expiresInDays: 30 })
    expect(res).toMatchObject({ success: true, rawKey: 'hmd_auto_secret', apiKey: { id: 'k-1' } })
  })

  it('revokes and verifies keys through the backend', async () => {
    await keysRevoke(admin({ method: 'DELETE', params: { id: 'k-1' } }))
    expect(calls[0]).toMatchObject({ url: 'http://backend.test/api/v1/automation-api-keys/k-1', opts: { method: 'DELETE' } })
    answer = { valid: false, message: 'The key lacks the scope.' }
    expect(await keysTest(admin({ method: 'POST', body: { rawKey: 'hmd_auto_x', requiredScope: 'security_groups:write' } }))).toEqual(answer)
    expect(calls[1]).toMatchObject({ url: 'http://backend.test/api/v1/automation-api-keys/verify', opts: { body: { rawKey: 'hmd_auto_x', requiredScope: 'security_groups:write' } } })
  })
})

describe('outside-IT automation routes', () => {
  it('forwards only the presented key (X-API-Key, Bearer or X-Extension-Key), never a session or tenant header', async () => {
    answer = { count: 0, keyId: 'k-1', data: [] }
    await automationList(ev({ url: '/api/v1/automation/security-groups/mappings?role=engineer', headers: {
      'x-api-key': 'hmd_auto_key', cookie: 'better-auth.session_token=sess-token.sig', 'x-organization-id': 'org-attacker'
    } }))
    expect(calls[0]!.url).toBe('http://backend.test/api/v1/automation/security-groups/mappings')
    expect(calls[0]!.opts.headers).toEqual({ 'X-Api-Key': 'hmd_auto_key' })
    expect(calls[0]!.opts.query).toEqual({ role: 'engineer' })
    expect(presentedAutomationKey(ev({ headers: { authorization: 'Bearer hmd_auto_b' } }))).toBe('hmd_auto_b')
    expect(presentedAutomationKey(ev({ headers: { 'x-extension-key': 'hmd_auto_c' } }))).toBe('hmd_auto_c')
  })

  it('answers 401 without a key and does not call the backend', async () => {
    await expect(automationList(ev())).rejects.toMatchObject({ statusCode: 401 })
    expect(calls).toHaveLength(0)
  })

  it('upserts, patches and evaluates with the backend DTOs and keeps backend refusals', async () => {
    const key = { 'x-api-key': 'hmd_auto_key' }
    answer = { created: true, keyId: 'k-1', mapping: { id: 'm-1' } }
    await automationUpsert(ev({ method: 'POST', headers: key, body: { groupIdentifier: 'g', displayName: 'd', mappedRole: 'engineer', ticketId: 'JIRA-1', autoCreateAuditTicket: true } }))
    expect(calls[0]!.opts.body).toMatchObject({ sourceTicketId: 'JIRA-1' })
    expect(calls[0]!.opts.body).not.toHaveProperty('autoCreateAuditTicket')

    await automationPatch(ev({ method: 'PATCH', headers: key, params: { id: 'm-1' }, body: { isEnabled: false, groupIdentifier: 'not-patchable' } }))
    expect(calls[1]).toMatchObject({ url: 'http://backend.test/api/v1/automation/security-groups/mappings/m-1', opts: { method: 'PATCH', body: { isEnabled: false } } })
    expect(calls[1]!.opts.body).not.toHaveProperty('groupIdentifier')

    await expect(automationEvaluate(ev({ method: 'POST', headers: key, body: { groupIdentifiers: [] } }))).rejects.toMatchObject({ statusCode: 400 })
    answer = Object.assign(new Error('forbidden'), { response: { status: 403 } })
    await expect(automationEvaluate(ev({ method: 'POST', headers: key, body: { groupIdentifiers: 'CN=A\nCN=B' } }))).rejects.toMatchObject({ statusCode: 403 })
    expect(calls[2]!.opts.body).toEqual({ groupIdentifiers: ['CN=A', 'CN=B'] })
  })

  it('forwards the membership sync with only the key and the backend body', async () => {
    const key = { 'x-api-key': 'hmd_auto_key', cookie: 'better-auth.session_token=sess-token.sig', 'x-organization-id': 'org-attacker' }
    answer = { success: true, message: 'ok', syncResult: { userId: 'u-1', matchedGroups: ['CN=A'], enrolledOrganizations: [], skipped: [] }, ticketReference: 'RITM1', keyId: 'k-1' }
    const res: any = await automationSync(ev({ method: 'POST', headers: key, body: { email: 'e@plant.corp', groupIdentifiers: [' CN=A ', 3], ticketId: 'RITM1', extra: 'dropped' } }))
    expect(res.syncResult.matchedGroups).toEqual(['CN=A'])
    expect(calls[0]).toMatchObject({ url: 'http://backend.test/api/v1/automation/security-groups/sync', opts: { method: 'POST', headers: { 'X-Api-Key': 'hmd_auto_key' } } })
    expect(calls[0]!.opts.body).toEqual({ email: 'e@plant.corp', groupIdentifiers: ['CN=A'], ticketId: 'RITM1' })
    await expect(automationSync(ev({ method: 'POST', headers: key, body: { groupIdentifiers: ['CN=A'] } }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(automationSync(ev({ method: 'POST', headers: key, body: { userId: 'u', groupIdentifiers: Array.from({ length: 501 }, (_, i) => `g${i}`) } }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(automationSync(ev({ method: 'POST', body: { userId: 'u', groupIdentifiers: ['g'] } }))).rejects.toMatchObject({ statusCode: 401 })
    expect(calls).toHaveLength(1)
    const docs: any = await automationDocs(ev())
    expect(JSON.stringify(docs)).toContain('/api/v1/automation/security-groups/sync')
  })

  it('reports an unreachable backend as 502', async () => {
    answer = new Error('ECONNREFUSED')
    await expect(automationList(ev({ headers: { 'x-api-key': 'k' } }))).rejects.toMatchObject({ statusCode: 502 })
  })
})
