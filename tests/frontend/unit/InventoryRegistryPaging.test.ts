import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// GET /api/inventory/registry: the backend pages (rows mapped to the page's parts, rollups and KPIs
// passed on); a backend without the endpoint is paged in the BFF with the same contract.
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: { id: 'u-1', name: 'Tess', role: 'technician' }, session: { token: 't', activeOrganizationId: 'org-a' } })) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import handler from '~~/server/api/inventory/registry.get'
import { pageParts, parseRegistryQuery, registryRowToPart } from '~~/server/utils/inventoryRegistryBackend'
import { partPlacement, toInventoryPart } from '~~/server/utils/inventoryBackend'

const ROW = {
  id: '11111111-1111-4111-8111-111111111111',
  name: 'BLT-002',
  displayName: 'Belt narrow',
  itemType: 'HardwareComponent',
  isStockItem: true,
  stockQuantity: 5,
  minStockThreshold: 10,
  costInHUF: 4000,
  manufacturerName: 'Bosch',
  storageLocation: 'Shelf A1',
  condition: 'New',
  equipmentStatus: 'InStorage',
  organizationId: 'org-a'
}
const KPIS = { totalPartsCount: 1, bulkCount: 1, serializedCount: 0, workingCount: 1, inServiceCount: 0, brokenCount: 0, newConditionCount: 1, usedConditionCount: 0, donorConditionCount: 0, obsoleteConditionCount: 0, scrapConditionCount: 0, lowStockAlertCount: 1, outOfStockAlertCount: 0, totalValuationHuf: 20000 }

let calls: Array<{ url: string; opts: any }> = []
let answer: (url: string, opts: any) => unknown

function get(query: string) {
  const headers = { cookie: 'better-auth.session_token=t.sig' }
  const url = `/api/inventory/registry?${query}`
  return handler({ method: 'GET', context: {}, headers: new Headers(headers), node: { req: { method: 'GET', url, headers }, res: {} }, path: url } as any)
}

beforeEach(() => {
  calls = []
  process.env.BACKEND_API_URL = 'http://backend.test'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
    calls.push({ url, opts })
    const res = answer(url, opts)
    if (res instanceof Error) throw res
    return res
  }))
})
afterEach(() => vi.unstubAllGlobals())

describe('inventory registry paging', () => {
  it('passes the placement filter to the backend; "all" means none', async () => {
    answer = () => ({ items: [], nextCursor: null, total: 0, rollups: { all: 0, optimal: 0, lowStock: 0, outOfStock: 0, serialized: 0, bulk: 0 }, kpis: KPIS })
    await get('placement=in_stock')
    await get('placement=IN_MACHINE')
    await get('placement=all')
    expect(calls.map(c => c.opts.query.placement)).toEqual(['in_stock', 'in_machine', undefined])
  })

  it('places items the way the backend does: the machine link wins, repair and scrap are elsewhere', () => {
    expect(partPlacement(null, 'InStorage')).toBe('in_stock')
    expect(partPlacement(null, '')).toBe('in_stock')
    expect(partPlacement('m-1', 'InStorage')).toBe('in_machine')
    expect(partPlacement(null, 'InMachine')).toBe('in_machine')
    expect(partPlacement('m-1', 'UnderRepair')).toBe('in_machine')
    expect(partPlacement(null, 'UnderRepair')).toBe('elsewhere')
    expect(partPlacement(null, 'Scrapped')).toBe('elsewhere')

    // The BFF's own paging (older backend) filters by it too, inside the rollups.
    const parts = [
      toInventoryPart({ ...ROW, id: 'a', name: 'A' } as any),
      toInventoryPart({ ...ROW, id: 'b', name: 'B', machineId: 'm-1', equipmentStatus: 'InMachine' } as any),
      toInventoryPart({ ...ROW, id: 'c', name: 'C', equipmentStatus: 'UnderRepair' } as any)
    ]
    const query = (placement?: string) => parseRegistryQuery({ placement })
    expect(pageParts(parts, query('in_stock'), 0).items.map(p => p.id)).toEqual(['a'])
    expect(pageParts(parts, query('in_machine'), 0).items.map(p => p.id)).toEqual(['b'])
    expect(pageParts(parts, query('in_stock'), 0).rollups.all).toBe(1)
    expect(pageParts(parts, query('all'), 0).total).toBe(3)
  })

  it('asks the backend for one page as the caller and maps its rows, rollups and KPIs', async () => {
    answer = () => ({ items: [ROW], nextCursor: 'c2', total: 1, rollups: { all: 3, optimal: 2, lowStock: 1, outOfStock: 0, serialized: 2, bulk: 1 }, kpis: KPIS })
    const page: any = await get('limit=50&sort=price&dir=desc&q=belt&stockAlert=low_stock&category=all')
    expect(calls).toHaveLength(1)
    expect(calls[0].url).toBe('http://backend.test/api/v1/inventory/registry')
    expect(calls[0].opts.headers.Authorization).toBe('Bearer t')
    expect(calls[0].opts.query).toMatchObject({ limit: 50, sort: 'price', dir: 'desc', q: 'belt', stockAlert: 'low_stock', category: undefined })
    expect(page.pagedBy).toBe('backend')
    expect(page.nextCursor).toBe('c2')
    expect(page.rollups).toEqual({ all: 3, optimal: 2, lowStock: 1, outOfStock: 0, serialized: 2, bulk: 1 })
    expect(page.items[0]).toMatchObject({ id: ROW.id, customIdentifier: 'BLT-002', name: 'Belt narrow', trackingType: 'bulk', quantity: 5, stockAlertStatus: 'low_stock', priceEur: 10, location: 'Shelf A1', manufacturer: { name: 'Bosch' } })
    expect(page.kpis).toMatchObject({ totalPartsCount: 1, lowStockAlertCount: 1, totalWarehouseValuationEur: 50 })
  })

  it('pages the merged lists itself when the backend has no registry endpoint', async () => {
    const parts = Array.from({ length: 5 }, (_, i) => ({ id: `0000000${i}-0000-4000-8000-000000000000`, name: `P-${i}`, isStockItem: i % 2 === 0, stockQuantity: i, minStockThreshold: 2, itemType: 'HardwareComponent' }))
    answer = (url) => {
      if (url.endsWith('/inventory/registry')) return Object.assign(new Error('bad'), { statusCode: 400, data: { title: 'One or more validation errors occurred.', errors: { id: ['The value \'registry\' is not valid.'] } } })
      if (url.endsWith('/inventory/parts')) return parts.filter(p => !p.isStockItem)
      if (url.endsWith('/inventory/stock')) return parts.filter(p => p.isStockItem)
      return []
    }
    const first: any = await get('limit=2')
    expect(first.pagedBy).toBe('bff')
    expect(first.total).toBe(5)
    expect(first.items.map((p: any) => p.customIdentifier)).toEqual(['P-0', 'P-1'])
    expect(first.nextCursor).toBe('bff.2')
    const second: any = await get(`limit=2&cursor=${first.nextCursor}`)
    expect(second.items.map((p: any) => p.customIdentifier)).toEqual(['P-2', 'P-3'])
    // The BFF cursor does not ask the backend for the registry again.
    expect(calls.filter(c => c.url.endsWith('/inventory/registry'))).toHaveLength(1)
  })

  it('passes other backend refusals through', async () => {
    answer = () => Object.assign(new Error('forbidden'), { statusCode: 403, data: { message: 'No.' } })
    await expect(get('limit=2')).rejects.toMatchObject({ statusCode: 403 })
  })

  it('BFF paging: rollups ignore the facets, rows and total do not; stable id tiebreak', () => {
    const parts = [
      { id: 'b', name: 'X', isStockItem: true, stockQuantity: 0, minStockThreshold: 1 },
      { id: 'a', name: 'X', isStockItem: true, stockQuantity: 1, minStockThreshold: 3 },
      { id: 'c', name: 'Y' }
    ].map(p => toInventoryPart(p as any))
    const page = pageParts(parts, parseRegistryQuery({ stockAlert: 'low_stock', limit: 10 }), 0)
    expect(page.items.map(p => p.id)).toEqual(['a'])
    expect(page.total).toBe(1)
    expect(page.rollups).toEqual({ all: 3, optimal: 1, lowStock: 1, outOfStock: 1, serialized: 1, bulk: 2 })
    expect(pageParts(parts, parseRegistryQuery({}), 0).items.map(p => p.id)).toEqual(['a', 'b', 'c'])
    expect(pageParts(parts, parseRegistryQuery({ dir: 'desc' }), 0).items.map(p => p.id)).toEqual(['c', 'b', 'a'])
  })

  it('normalises the query and maps a row without manufacturer or stock', () => {
    expect(parseRegistryQuery({ limit: '9999', sort: 'colour', dir: 'up' })).toMatchObject({ limit: 500, sort: 'identifier', dir: 'asc' })
    expect(registryRowToPart({ id: 'x', name: 'SRV-1', itemType: 'SoftwareAsset', isStockItem: false } as any)).toMatchObject({ category: 'Software', trackingType: 'serialized', quantity: 1, manufacturer: { name: 'Unknown' } })
  })
})
