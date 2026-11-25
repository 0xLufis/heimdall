import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Suppliers, asset templates and spare-part policies come from the backend's /api/v1/parts-catalogue.
const state = vi.hoisted(() => ({ role: 'engineering_admin' }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: { id: 'u', email: 'u@x', role: state.role }, session: { token: 'tok', activeOrganizationId: 'org-a' } })) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import suppliersGet from '~~/server/api/inventory/suppliers.get'
import suppliersPost from '~~/server/api/inventory/suppliers.post'
import supplierPut from '~~/server/api/inventory/suppliers/[id].put'
import supplierDelete from '~~/server/api/inventory/suppliers/[id].delete'
import treeGet from '~~/server/api/inventory/templates/tree.get'
import templatePost from '~~/server/api/inventory/templates/index.post'
import templatePatch from '~~/server/api/inventory/templates/[id].patch'
import templateDelete from '~~/server/api/inventory/templates/[id].delete'
import sparesGet from '~~/server/api/inventory/spare-parts/index.get'
import policyPost from '~~/server/api/inventory/spare-parts/policies.post'
import policyDelete from '~~/server/api/inventory/spare-parts/policies/[id].delete'
import { convertCurrency, sparePartsReporting, withCoverage } from '~~/server/utils/partsCatalogueBackend'

const B = 'http://backend.test/api/v1/parts-catalogue'
let calls: Array<{ url: string; method: string; body?: any; query?: any; headers?: any }> = []
let answer: (url: string, method: string, body: any) => any

function ev(method: string, opts: { params?: Record<string, string>; body?: unknown; path?: string } = {}) {
  const path = opts.path ?? '/api/inventory/x'
  const headers = { cookie: 'better-auth.session_token=tok.sig', 'content-type': 'application/json' }
  return { method, path, context: { params: opts.params ?? {} }, headers: new Headers(headers), node: { req: { method, url: path, headers }, res: {} }, _requestBody: opts.body === undefined ? undefined : JSON.stringify(opts.body) } as any
}

beforeEach(() => {
  calls = []
  state.role = 'engineering_admin'
  process.env.BACKEND_API_URL = 'http://backend.test'
  answer = (url, method, body) => {
    if (url.endsWith('/asset-templates')) return method === 'GET'
      ? [{ id: 'tmpl-ipc-controller', name: 'IPC', extendsTemplateId: 'tmpl-base-hardware' }, { id: 'tmpl-free', name: 'Free' }]
      : { id: 'tmpl-new-1234', ...body }
    if (url.endsWith('/asset-templates/tmpl-ipc-controller')) return { id: 'tmpl-ipc-controller', name: 'IPC', extendsTemplateId: 'tmpl-base-hardware' }
    if (url.endsWith('/asset-templates/tmpl-base-hardware')) return { id: 'tmpl-base-hardware', name: 'Base' }
    if (url.endsWith('/spare-part-policies') && method === 'GET') return [
      { id: 'sp-101', machineId: 'L01-OP010', partId: 'prt-ser-101', alternatePartIds: ['prt-ser-102'], requiredSparesCalculated: 2, unitPriceEur: 3200, fractionalRatio: 0.3333, activeMachinesInProduction: 6 },
      { id: 'sp-9', machineId: 'M', partId: '11111111-1111-4111-8111-111111111111', requiredSparesCalculated: 1, unitPriceEur: 10, onHandSpares: 3, alternativeSparesAvailable: 0, coverageStatus: 'surplus', totalHoldingValuationEur: 30 }
    ]
    if (url.endsWith('/spare-part-policies/sp-101') && method === 'GET') return { id: 'sp-101', machineId: 'L01-OP010', partId: 'prt-ser-101', fractionalRatio: 0.3333, activeMachinesInProduction: 6, requiredSparesCalculated: 2, effectiveMinQuantity: null, unitPriceEur: 3200 }
    if (url.endsWith('/import')) return { suppliers: { created: body.suppliers.length, updated: 0 }, templates: { created: body.templates.length, updated: 0 }, sparePartsPolicies: { created: body.sparePartsPolicies.length, updated: 0 }, rejected: [] }
    if (method === 'GET') return []
    return { ...body, requiredSparesCalculated: 4 }
  }
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
    const method = opts.method || 'GET'
    calls.push({ url, method, body: opts.body, query: opts.query, headers: opts.headers })
    return answer(url, method, opts.body)
  }))
})
afterEach(() => vi.unstubAllGlobals())

describe('suppliers', () => {
  it('list, create, replace and delete through the backend as the caller', async () => {
    await suppliersGet(ev('GET'))
    await suppliersPost(ev('POST', { body: { name: 'Phoenix Contact', leadTimeDays: 7 } }))
    await supplierPut(ev('PUT', { params: { id: 'supp-phoenix' }, body: { name: 'Phoenix Contact', leadTimeDays: 5 } }))
    await supplierDelete(ev('DELETE', { params: { id: 'supp-phoenix' } }))
    expect(calls.map(c => `${c.method} ${c.url}`)).toEqual([
      `GET ${B}/suppliers`, `POST ${B}/suppliers`, `PUT ${B}/suppliers/supp-phoenix`, `DELETE ${B}/suppliers/supp-phoenix`
    ])
    expect(calls[2]!.body).toEqual({ name: 'Phoenix Contact', leadTimeDays: 5, id: 'supp-phoenix' })
    expect(calls[0]!.headers).toEqual({ Authorization: 'Bearer tok', 'X-Organization-Id': 'org-a' })
    await expect(supplierDelete(ev('DELETE', { params: { id: '../x' } }))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('needs ComponentManagement for writes', async () => {
    state.role = 'operator'
    await expect(suppliersPost(ev('POST', { body: { name: 'X' } }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(supplierDelete(ev('DELETE', { params: { id: 'supp-x' } }))).rejects.toMatchObject({ statusCode: 403 })
    expect(calls).toHaveLength(0)
  })
})

describe('asset templates', () => {
  it('lists backend templates with the backend parts instantiated from each (the BFF holds no parts)', async () => {
    const res: any = await treeGet(ev('GET'))
    expect(res.templates.map((t: any) => t.instances)).toEqual([[], []])
  })

  it('creates and patches with the template itself (no instances, no actor)', async () => {
    await templatePost(ev('POST', { body: { template: { name: 'Delta Robot', instances: [{ id: 'x' }], topLevelCategory: 'Hardware' }, actor: { id: 'a' } } }))
    expect(calls[0]).toMatchObject({ method: 'POST', url: `${B}/asset-templates`, body: { name: 'Delta Robot', topLevelCategory: 'Hardware' } })
    expect(calls[0]!.body.instances).toBeUndefined()
    await templatePatch(ev('PATCH', { params: { id: 'tmpl-free' }, body: { updates: { description: 'x' }, actor: {} } }))
    expect(calls[1]).toMatchObject({ method: 'PATCH', url: `${B}/asset-templates/tmpl-free`, body: { description: 'x' } })
  })

  it('deletes through the backend, which refuses a template still in use', async () => {
    await expect(templateDelete(ev('DELETE', { params: { id: 'tmpl-free' } }))).resolves.toMatchObject({ success: true })
    expect(calls[0]).toMatchObject({ method: 'DELETE', url: `${B}/asset-templates/tmpl-free` })
  })
})

describe('spare-part policies', () => {
  it('lists policies with the backend\'s coverage, unknown coverage for parts the backend does not stock, and the totals', async () => {
    const res: any = await sparesGet(ev('GET', { path: '/api/inventory/spare-parts?machineId=L01-OP010' }))
    expect(calls[0]!.query).toEqual({ machineId: 'L01-OP010', partId: undefined })
    const sp101 = res.spareParts.find((s: any) => s.id === 'sp-101')
    // Review ssr-bff 4.1: no stock from BFF parts; an uncounted stock is unknown, not a critical shortage.
    expect(sp101).toMatchObject({ onHandSpares: null, alternativeSparesAvailable: null, coverageStatus: 'unknown', totalHoldingValuationEur: 0 })
    expect(res.spareParts.find((s: any) => s.id === 'sp-9')).toMatchObject({ onHandSpares: 3, coverageStatus: 'surplus' })
    expect(res.reporting.totalDefinedSpareParts).toBe(2)
  })

  it('updates by reading, merging and replacing; creates without an id; deletes', async () => {
    const res: any = await policyPost(ev('POST', { body: { id: 'sp-101', activeMachinesInProduction: '12', upperBoundQuantity: 2 } }))
    expect(calls.map(c => `${c.method} ${c.url}`)).toEqual([`GET ${B}/spare-part-policies/sp-101`, `PUT ${B}/spare-part-policies/sp-101`])
    expect(calls[1]!.body).toMatchObject({ id: 'sp-101', machineId: 'L01-OP010', activeMachinesInProduction: 12, upperBoundQuantity: 2, fractionalRatio: 0.3333 })
    expect(calls[1]!.body.requiredSparesCalculated).toBeUndefined()
    expect(res.sparePart.requiredSparesCalculated).toBe(4)
    await policyPost(ev('POST', { body: { machineId: 'M', partId: 'P', fractionalRatio: 0.5 } }))
    expect(calls.at(-1)).toMatchObject({ method: 'POST', url: `${B}/spare-part-policies` })
    await expect(policyPost(ev('POST', { body: { id: 'sp-101', fractionalRatio: 'abc' } }))).rejects.toMatchObject({ statusCode: 400 })
    await policyDelete(ev('DELETE', { params: { id: 'sp-101' } }))
    expect(calls.at(-1)).toMatchObject({ method: 'DELETE', url: `${B}/spare-part-policies/sp-101` })
  })
})

describe('spare-part reporting helpers', () => {
  it('keeps the backend\'s coverage and totals the known valuations', () => {
    const known = withCoverage({ id: 'a', machineId: 'M', partId: 'p', requiredSparesCalculated: 2, unitPriceEur: 10, onHandSpares: 1, alternativeSparesAvailable: 1, coverageStatus: 'covered', totalHoldingValuationEur: 10 } as any)
    const unknown = withCoverage({ id: 'b', machineId: 'M', partId: 'q', requiredSparesCalculated: 1, unitPriceEur: 5 } as any)
    expect(known).toMatchObject({ onHandSpares: 1, coverageStatus: 'covered' })
    expect(unknown).toMatchObject({ onHandSpares: null, coverageStatus: 'unknown' })
    const report = sparePartsReporting([known, unknown])
    expect(report).toMatchObject({ totalDefinedSpareParts: 2, totalCovered: 1, totalShortages: 0, criticalShortages: 0, totalHoldingValuationEur: 10 })
    expect(report.currencyConversions).toEqual({ HUF: 4000, USD: 10.8, GBP: 8.5 })
    expect(convertCurrency(1000, 'xyz')).toBe(1000)
  })
})
