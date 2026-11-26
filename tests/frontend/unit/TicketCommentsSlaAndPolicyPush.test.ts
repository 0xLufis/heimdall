import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Ticket comments and service logs come from the backend; SLA figures are the backend's; the
// master policy push names its organisation scope.
const getSession = vi.fn()
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: (...a: unknown[]) => getSession(...a) } } }))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import commentHandler from '~~/server/api/tickets/[id]/comments.post'
import ticketPatchHandler from '~~/server/api/tickets/[id].patch'
import ticketGetHandler from '~~/server/api/tickets/[id].get'
import { mergeTicketComments, backendCommentContent, resetPendingTransitions } from '~~/server/utils/ticketCommentsBackend'
import { findCachedTicket, resetTicketsStore, SYSTEM_TICKET_SCOPE } from '~~/server/utils/ticketsStore'
import { serverSlaFromFleetSummary, withServerSla } from '~/utils/ticketSla'
import { MASTER_POLICY_AGENT_SETTINGS, masterPolicyPushBody, describeMasterPolicyPush } from '~/utils/masterPolicyPush'

const ID = '0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d'
const ORIGINAL_ENV = { ...process.env }
let calls: Array<{ url: string; method: string; body?: any; headers?: any; query?: any }> = []
let routes: Record<string, (body?: any) => any> = {}

function ev(path: string, options: { method?: string; params?: Record<string, string>; body?: unknown } = {}) {
  const headers = { cookie: 'better-auth.session_token=tok.sig' }
  return {
    method: options.method || 'GET',
    context: { params: options.params || { id: ID }, auth: { user: { id: 'u-tech', name: 'Tess Tech', role: 'technician' } } },
    headers: new Headers(headers),
    node: { req: { method: options.method || 'GET', url: path, headers }, res: {} },
    path,
    _requestBody: options.body === undefined ? undefined : JSON.stringify(options.body)
  } as any
}

beforeEach(() => {
  resetTicketsStore()
  resetPendingTransitions()
  calls = []
  process.env.BACKEND_API_URL = 'http://backend.test'
  getSession.mockResolvedValue({ user: { id: 'u-tech', name: 'Tess Tech', role: 'technician' }, session: { token: 'tok', activeOrganizationId: 'org-a' } })
  routes = {
    [`GET /api/v1/tickets/${ID}`]: () => ({ id: ID, title: 'Spindle', status: 'Open', priority: 'High', organizationId: 'org-a', slaDueAt: '2026-11-13T12:00:00Z' }),
    [`GET /api/v1/tickets/${ID}/comments`]: () => [{ id: 'c-1', ticketId: ID, author: 'Ana', content: 'Checked the drive.', createdAt: '2026-11-13T09:00:00Z' }],
    [`POST /api/v1/tickets/${ID}/comments`]: body => ({ id: 'c-2', ticketId: ID, author: 'Tess Tech', content: body.content, createdAt: '2026-11-13T10:00:00Z' }),
    [`GET /api/v1/tickets/${ID}/service-logs`]: () => [{ id: 'l-1', machineId: 'm-1', entryType: 'PartReplacement', summary: 'Belt', author: 'Ana', timestamp: '2026-11-13T09:30:00Z', linkedTicketId: ID }],
    'GET /api/v1/Machine/OP10/service-logs': () => []
  }
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
    const method = opts.method || 'GET'
    const path = url.replace('http://backend.test', '')
    calls.push({ url: path, method, body: opts.body, headers: opts.headers, query: opts.query })
    const route = routes[`${method} ${path}`]
    if (!route) throw Object.assign(new Error('not found'), { response: { status: 404 } })
    return route(opts.body)
  }))
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

describe('ticket comments are stored by the backend', () => {
  it('posts the comment to the backend as the caller and caches it with the transition the caller just made', async () => {
    routes[`PATCH /api/v1/tickets/${ID}/status`] = () => ({})
    routes[`PUT /api/v1/tickets/${ID}`] = () => ({})
    await ticketPatchHandler(ev(`/api/tickets/${ID}`, { method: 'PATCH', body: { status: 'InProgress' } }))
    calls = []
    const res: any = await commentHandler(ev(`/api/tickets/${ID}/comments`, {
      method: 'POST', body: { content: '', authorName: 'Forged Name', transition: { fromStatus: 'Open', toStatus: 'InProgress' } }
    }))
    const post = calls.find(c => c.method === 'POST')!
    expect(post.url).toBe(`/api/v1/tickets/${ID}/comments`)
    expect(post.headers).toEqual({ Authorization: 'Bearer tok' })
    // Only the content; the author is the backend's caller, never the body's.
    expect(post.body).toEqual({ content: 'Status Open → InProgress' })
    expect(res.comment).toMatchObject({ id: 'c-2', authorName: 'Tess Tech', authorUserId: 'u-tech', transition: { fromStatus: 'Open', toStatus: 'InProgress', actor: 'Tess Tech' } })
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, ID)!.comments.map(c => c.id)).toContain('c-2')
  })

  // Security review r10 D-4: `transition` and `attachments` from the body were kept verbatim and shown to everyone.
  it('ignores a transition the caller did not make (no status change, forged reason)', async () => {
    const res: any = await commentHandler(ev(`/api/tickets/${ID}/comments`, {
      method: 'POST', body: { content: 'ok', transition: { fromStatus: 'Open', toStatus: 'Closed', reason: 'approved by plant director' } }
    }))
    expect(res.comment.transition).toBeUndefined()
    expect(calls.find(c => c.method === 'POST')!.body).toEqual({ content: 'ok' })
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, ID)!.comments.find(c => c.id === 'c-2')!.transition).toBeUndefined()
  })

  it('refuses a transition-only comment the caller did not make, and claims a real one only once', async () => {
    await expect(commentHandler(ev(`/api/tickets/${ID}/comments`, {
      method: 'POST', body: { content: '', transition: { fromStatus: 'Open', toStatus: 'InProgress' } }
    }))).rejects.toMatchObject({ statusCode: 400 })
    routes[`PATCH /api/v1/tickets/${ID}/status`] = () => ({})
    routes[`PUT /api/v1/tickets/${ID}`] = () => ({})
    await ticketPatchHandler(ev(`/api/tickets/${ID}`, { method: 'PATCH', body: { status: 'InProgress' } }))
    const once = { method: 'POST', body: { content: '', transition: { fromStatus: 'Open', toStatus: 'InProgress', reason: 'forged' } } }
    const res: any = await commentHandler(ev(`/api/tickets/${ID}/comments`, once))
    expect(res.comment.transition).toEqual({ fromStatus: 'Open', toStatus: 'InProgress', actor: 'Tess Tech' })
    await expect(commentHandler(ev(`/api/tickets/${ID}/comments`, once))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('keeps only attachments the backend lists for the ticket, with the backend\'s name and link', async () => {
    routes[`GET /api/v1/tickets/${ID}/attachments`] = () => [{ id: 'a-1', fileName: 'real.png', contentType: 'image/png', fileSize: 10, createdAt: '2026-11-13T09:00:00Z' }]
    const res: any = await commentHandler(ev(`/api/tickets/${ID}/comments`, {
      method: 'POST',
      body: { content: 'see files', attachments: [
        { id: 'a-1', fileName: 'signed-approval.pdf', url: '/api/v1/tickets/other/attachments/x' },
        { id: 'x-9', fileName: 'fake.pdf', url: 'data:image/png;base64,AAAA' }
      ] }
    }))
    expect(res.comment.attachments).toHaveLength(1)
    expect(res.comment.attachments[0]).toMatchObject({ id: 'a-1', fileName: 'real.png', url: `/api/v1/tickets/${ID}/attachments/a-1` })
  })

  it('refuses a comment over the backend\'s 10,000 characters before the backend', async () => {
    await expect(commentHandler(ev(`/api/tickets/${ID}/comments`, { method: 'POST', body: { content: 'x'.repeat(10_001) } })))
      .rejects.toMatchObject({ statusCode: 400 })
    expect(calls.filter(c => c.method === 'POST')).toEqual([])
  })

  it('passes a backend refusal through and caches nothing', async () => {
    routes[`POST /api/v1/tickets/${ID}/comments`] = () => { throw Object.assign(new Error('forbidden'), { response: { status: 403 } }) }
    await expect(commentHandler(ev(`/api/tickets/${ID}/comments`, { method: 'POST', body: { content: 'x' } }))).rejects.toMatchObject({ statusCode: 403 })
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, ID)?.comments ?? []).toHaveLength(0)
  })

  it('answers the ticket with the backend\'s comments (server SLA due date untouched)', async () => {
    const res: any = await ticketGetHandler(ev(`/api/tickets/${ID}`))
    expect(res.ticket.comments.map((c: any) => [c.id, c.authorName, c.content])).toEqual([['c-1', 'Ana', 'Checked the drive.']])
    expect(res.ticket.slaDueAt).toBe('2026-11-13T12:00:00Z')
  })

  it('merges cached decorations and system transition notes, oldest first', () => {
    const merged = mergeTicketComments(
      [{ id: 'c-1', ticketId: ID, authorUserId: '', authorName: 'Ana', content: 'new text', createdAt: '2026-11-13T09:00:00Z' }],
      [
        { id: 'c-1', ticketId: ID, authorUserId: 'u-ana', authorName: 'Ana', content: 'old text', createdAt: '2026-11-13T09:00:00Z', attachments: [{ id: 'a', ticketId: ID, fileName: 'x.png', contentType: 'image/png', fileSize: 1, uploadedAt: '' }] },
        { id: 's-1', ticketId: ID, authorUserId: 'system', authorName: 'System', content: '', createdAt: '2026-11-13T08:00:00Z', transition: { fromStatus: 'Open', toStatus: 'InProgress' } },
        { id: 'gone', ticketId: ID, authorUserId: 'u-x', authorName: 'X', content: 'deleted in backend', createdAt: '2026-11-13T07:00:00Z' }
      ])
    expect(merged.map(c => c.id)).toEqual(['s-1', 'c-1'])
    expect(merged[1]).toMatchObject({ content: 'new text', authorUserId: 'u-ana', attachments: [{ fileName: 'x.png' }] })
  })

  it('gives attachment-only and empty comments a readable content or refuses them', () => {
    expect(backendCommentContent('  ', undefined, [{ fileName: 'a.pdf' }])).toBe('Attached a.pdf')
    expect(backendCommentContent('')).toBe('')
  })
})

describe('ticket SLA figures come from the backend', () => {
  const base = { totalTickets: 4, openCount: 4, inProgressCount: 0, pendingCount: 0, resolvedCount: 0, closedCount: 0, escalatedCount: 0, criticalCount: 1, overdueCount: 0, slaCompliancePercent: null }

  it('takes compliance and breached open tickets from the fleet summary', () => {
    const sla = serverSlaFromFleetSummary({ slaCompliancePercentage: 87.456, slaWarnings: [{ state: 'AtRisk' }], slaWarningTotal: 3, maintenanceBacklog: { criticalBreached: 2 } })
    expect(sla).toMatchObject({ compliancePercentage: 87.5, breachedOpenCount: 2, warningTotal: 3 })
    expect(withServerSla(base, sla)).toMatchObject({ slaCompliancePercent: 87.5, overdueCount: 2 })
  })

  it('reports compliance as unknown without a summary instead of inventing one', () => {
    expect(serverSlaFromFleetSummary({ unrelated: true })).toBeNull()
    expect(serverSlaFromFleetSummary({ slaCompliancePercentage: null, slaWarnings: [] })?.compliancePercentage).toBeNull()
    const now = Date.parse('2026-11-13T12:00:00Z')
    const tickets = [{ slaDueAt: '2026-11-13T11:00:00Z', status: 'Open' }, { slaDueAt: '2026-11-13T11:00:00Z', status: 'Resolved' }, { slaDueAt: null, status: 'Open' }]
    expect(withServerSla(base, null, tickets, now)).toMatchObject({ slaCompliancePercent: null, overdueCount: 1 })
  })

  it('no longer computes a due date when the BFF creates a ticket', async () => {
    const { readFileSync } = await import('node:fs')
    const { resolve } = await import('node:path')
    const src = readFileSync(resolve(__dirname, '../../../src/frontend/web/server/api/tickets/index.post.ts'), 'utf-8')
    expect(src).not.toMatch(/slaHours|3600 \* 1000/)
  })
})

describe('master policy push: agent settings only (follow-up configure-page-settings)', () => {
  it('leaves out what the agent does not have, so it does not refuse the whole policy', () => {
    // A template stored before the egress limit, the delta evaluation algorithm and the deadband left the agent.
    const stored = {
      configSchemaVersion: '1.0.0', enforceHardwareBinding: true, spoolEncryptionMode: 'AES_256_GCM', telemetryPayloadEncryption: false,
      allowRemoteExecution: true, piiScrubberStrictLevel: 'Strict', maxNetworkEgressBytesPerSec: 1048576, deltaEvaluationAlgorithm: 'xxHash64',
      deadbandTolerancePercentage: 1.0, maxSpoolDiskMb: 500, maxMemoryMb: 512, heartbeatIntervalSeconds: 10
    }
    const sent = JSON.parse(masterPolicyPushBody(stored, { kind: 'active-organization' }).policyJson)
    for (const removed of ['maxNetworkEgressBytesPerSec', 'deltaEvaluationAlgorithm', 'deadbandTolerancePercentage', 'piiScrubberStrictLevel']) expect(sent).not.toHaveProperty(removed)
    expect(sent).toMatchObject({ maxSpoolDiskMb: 500, maxMemoryMb: 512, heartbeatIntervalSeconds: 10, allowRemoteExecution: true })
    expect(masterPolicyPushBody(null, { kind: 'active-organization' })).toEqual({ policyJson: '{}' })
  })

  it('names only settings the agent has (AgentConfig), which refuses any other key', async () => {
    const { readFileSync } = await import('node:fs')
    const { resolve } = await import('node:path')
    const agentConfig = readFileSync(resolve(__dirname, '../../../src/agent/Heimdall.Agent.Daemon/ConfigurationService.cs'), 'utf-8')
    const properties = new Set([...agentConfig.matchAll(/public [\w<>?,. ]+ (\w+) \{ get; set; \}/g)].map(m => m[1]!.toLowerCase()))
    for (const key of MASTER_POLICY_AGENT_SETTINGS) expect(properties.has(key.toLowerCase()), key).toBe(true)
  })

  it('the settings page offers none of the removed settings any more', async () => {
    const { readFileSync } = await import('node:fs')
    const { resolve } = await import('node:path')
    const page = readFileSync(resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/admin/system-settings.vue'), 'utf-8')
    expect(page).not.toMatch(/maxNetworkEgressBytesPerSec|deadbandTolerancePercentage|deltaEvaluationAlgorithm|piiScrubberStrictLevel|PII & IP Scrubber/)
  })
})

describe('master policy push scope', () => {
  it('targets the active organisation unless every organisation is chosen explicitly', () => {
    expect(masterPolicyPushBody({ maxMemoryMb: 512 }, { kind: 'active-organization' })).toEqual({ policyJson: '{"maxMemoryMb":512}' })
    expect(masterPolicyPushBody({}, { kind: 'organization', organizationId: ' org-b ' })).toEqual({ policyJson: '{}', organizationId: 'org-b' })
    expect(masterPolicyPushBody({}, { kind: 'all-organizations' })).toEqual({ policyJson: '{}', allOrganizations: true })
    expect(describeMasterPolicyPush({ dispatchedCount: 3, skippedCount: 1 }, { kind: 'active-organization' })).toBe('Master policy saved and queued for 3 edge agents of the active organisation (1 without machine identifier skipped).')
  })
})
