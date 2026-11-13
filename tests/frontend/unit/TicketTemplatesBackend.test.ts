import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { existsSync } from 'node:fs'
import { resolve } from 'node:path'

// /api/tickets/templates* pass through to the backend's ticket-templates as the caller; no BFF catalogue.
const state = vi.hoisted(() => ({ role: 'engineering_admin' }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: { id: 'u-1', name: 'E', email: 'e@x', role: state.role }, session: { token: 't', activeOrganizationId: 'org-a' } })) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import listHandler from '~~/server/api/tickets/templates.get'
import postHandler from '~~/server/api/tickets/templates.post'
import putHandler from '~~/server/api/tickets/templates.put'
import deleteHandler from '~~/server/api/tickets/templates/[id].delete'
import importHandler from '~~/server/api/tickets/templates/import.post'
import { TICKET_TEMPLATE_SEED } from '~~/server/utils/ticketTemplateSeed'
import { ticketTemplateBody } from '~~/server/utils/ticketTemplatesBackend'

const ID = '70707070-7070-4070-8070-707070707070'
let calls: Array<{ url: string; opts: any }> = []

function event(method: string, opts: { path?: string; body?: unknown; params?: Record<string, string> } = {}) {
  const path = opts.path ?? '/api/tickets/templates'
  const headers: Record<string, string> = { cookie: 'better-auth.session_token=t.sig', 'content-type': 'application/json' }
  return { method, path, context: { params: opts.params ?? {} }, headers: new Headers(headers), node: { req: { method, url: path, headers }, res: {} }, _requestBody: opts.body === undefined ? undefined : JSON.stringify(opts.body) } as any
}

beforeEach(() => {
  calls = []
  state.role = 'engineering_admin'
  process.env.BACKEND_API_URL = 'http://backend.test'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
    calls.push({ url, opts })
    if (opts.method === 'POST' && url.endsWith('/import')) return { created: opts.body.length, updated: 0, rejected: [] }
    if (opts.method === 'DELETE') return null
    if (opts.method && opts.method !== 'GET') return { id: ID, ...opts.body }
    return { templates: [{ id: ID, errorCode: 'E-MOT-01' }], total: 1, categories: ['Error'], errorGroups: ['Motion & Drive'] }
  }))
})
afterEach(() => vi.unstubAllGlobals())

describe('ticket templates in the backend', () => {
  it('lists with the filters forwarded and the caller\'s headers', async () => {
    const res: any = await listHandler(event('GET', { path: '/api/tickets/templates?category=Error&machineType=pressing&q=axis' }))
    expect(res.total).toBe(1)
    expect(calls[0].url).toBe('http://backend.test/api/v1/ticket-templates')
    expect(calls[0].opts.query).toEqual({ category: 'Error', machineType: 'pressing', search: 'axis' })
    expect(calls[0].opts.headers).toEqual({ Authorization: 'Bearer t', 'X-Organization-Id': 'org-a' })
  })

  it('creates, updates by GUID and deletes; templates always start Open', async () => {
    const created: any = await postHandler(event('POST', { body: { id: 'E-CUST-99', errorCode: 'E-CUST-99', category: 'Error', shortDescription: 'Gripper', targetKanbanState: 'InProgress' } }))
    expect(created.success).toBe(true)
    expect(calls[0].opts.body).toMatchObject({ errorCode: 'E-CUST-99', targetKanbanState: 'Open' })
    expect(calls[0].opts.body.id).toBeUndefined()

    await putHandler(event('PUT', { body: { id: ID, errorCode: 'E-MOT-01', category: 'Error', shortDescription: 'x', assignedTechnologies: ['Vision'] } }))
    expect(calls[1]).toMatchObject({ url: `http://backend.test/api/v1/ticket-templates/${ID}`, opts: { method: 'PUT', body: { assignedTechnologies: ['Vision'] } } })
    // The former error-code ids are not backend ids.
    await expect(putHandler(event('PUT', { body: { id: 'E-MOT-01', errorCode: 'E-MOT-01' } }))).rejects.toMatchObject({ statusCode: 400 })

    await expect(deleteHandler(event('DELETE', { params: { id: ID } }))).resolves.toEqual({ success: true })
    expect(calls.at(-1)).toMatchObject({ url: `http://backend.test/api/v1/ticket-templates/${ID}`, opts: { method: 'DELETE' } })
  })

  it('imports the standard catalogue on request (upsert by error code in the backend)', async () => {
    const res: any = await importHandler(event('POST', { path: '/api/tickets/templates/import', body: { seed: true } }))
    expect(res.created).toBe(TICKET_TEMPLATE_SEED.length)
    expect(calls[0].url).toBe('http://backend.test/api/v1/ticket-templates/import')
    expect(calls[0].opts.body[0]).toMatchObject({ errorCode: 'E-MOT-01', sampleFbState: { blockName: 'FB_AxisControl' } })
    await expect(importHandler(event('POST', { path: '/api/tickets/templates/import', body: {} }))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('needs FunctionalSettingsManagement for every write', async () => {
    state.role = 'technician'
    await expect(postHandler(event('POST', { body: { errorCode: 'X', category: 'Error', shortDescription: 'x' } }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(deleteHandler(event('DELETE', { params: { id: ID } }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(importHandler(event('POST', { body: { seed: true } }))).rejects.toMatchObject({ statusCode: 403 })
    expect(calls).toHaveLength(0)
  })

  it('shapes the backend body and has no BFF catalogue any more', () => {
    expect(ticketTemplateBody({ errorCode: ' e-1 ', sampleFbState: { blockName: 'FB' }, defaultTags: ['#a', 3] })).toMatchObject({ errorCode: 'e-1', sampleFbState: { blockName: 'FB', state: 'FAULT' }, defaultTags: ['#a'] })
    expect(existsSync(resolve(__dirname, '../../../src/frontend/web/server/utils/ticketTemplatesStore.ts'))).toBe(false)
  })
})
