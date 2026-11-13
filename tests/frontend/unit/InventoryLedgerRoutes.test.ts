import { describe, it, expect, vi, beforeEach } from 'vitest'

// Inventory movements go through the backend's usage ledger endpoints.
const backendFetch = vi.hoisted(() => vi.fn())
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/authz', () => ({ requirePolicy: vi.fn(async () => ({ id: 'u', role: 'system_admin' })) }))

import useHandler from '../../../src/frontend/web/server/api/inventory/parts/[id]/use.post'
import serializeHandler from '../../../src/frontend/web/server/api/inventory/parts/[id]/serialize-on-use.post'
import lifecycleHandler from '../../../src/frontend/web/server/api/inventory/parts/[id]/lifecycle.post'
import patchHandler from '../../../src/frontend/web/server/api/inventory/parts/[id]/patch'
import partAuditHandler from '../../../src/frontend/web/server/api/inventory/parts/[id]/audit.get'
import { ledgerRowToAuditLog } from '~/utils/inventoryLedger'

const ID = 'c1b15015-cff1-5825-8ed4-6dfe1627ab63'
const MACHINE = '10101010-1010-1010-1010-101010101010'
const item = { id: ID, name: 'STK-1', isStockItem: true, stockQuantity: 2, equipmentStatus: 'InStorage', condition: 'New' }
const record = { id: 'r-1', inventoryItemId: ID, kind: 'Consume', quantityDelta: -2, quantityAfter: 2, performedBy: 'tess', performedAt: '2026-11-13T08:00:00Z' }

function ev(body: unknown, id = ID, url = `/api/inventory/parts/${id}/x`) {
  return {
    method: 'POST',
    context: { params: { id } },
    headers: new Headers(),
    node: { req: { method: 'POST', url, headers: {} }, res: {} },
    path: url,
    _requestBody: body === undefined ? undefined : JSON.stringify(body)
  } as any
}

beforeEach(() => {
  backendFetch.mockReset()
  backendFetch.mockImplementation(async () => ({ item, record }))
})

describe('inventory ledger routes', () => {
  it('uses stock through POST /inventory/{id}/use with the cost centre (no read-modify-write)', async () => {
    const res: any = await useHandler(ev({ quantity: 2, costCenter: { project: 'PRJ-1' }, machineId: 'not-a-guid' }))
    expect(backendFetch).toHaveBeenCalledTimes(1)
    const [, path, opts] = backendFetch.mock.calls[0]!
    expect(path).toBe(`inventory/${ID}/use`)
    expect(opts).toMatchObject({ method: 'POST', body: { quantity: 2, costCenter: { project: 'PRJ-1' }, machineId: null } })
    expect(res.record).toMatchObject({ action: 'use_part', quantityDelta: -2 })
  })

  it('passes the backend 409 for short stock through', async () => {
    backendFetch.mockRejectedValueOnce(Object.assign(new Error('short'), { statusCode: 409 }))
    await expect(useHandler(ev({ quantity: 5, costCenter: { project: 'P' } }))).rejects.toMatchObject({ statusCode: 409 })
  })

  it('refuses a missing cost centre or quantity before calling the backend', async () => {
    await expect(useHandler(ev({ quantity: 1, costCenter: { technician: 'x' } }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(useHandler(ev({ quantity: 0, costCenter: { project: 'P' } }))).rejects.toMatchObject({ statusCode: 400 })
    expect(backendFetch).not.toHaveBeenCalled()
  })

  it('serializes a unit with a serial number and a station or justification', async () => {
    backendFetch.mockResolvedValueOnce({ item, record: { ...record, kind: 'Serialize' }, serializedItem: { id: 'new', name: 'SER-1', serialNumber: 'SN-1' } })
    const res: any = await serializeHandler(ev({ serialNumber: 'SN-1', machineId: MACHINE }))
    expect(backendFetch.mock.calls[0]![1]).toBe(`inventory/${ID}/serialize`)
    expect(backendFetch.mock.calls[0]![2].body).toMatchObject({ serialNumber: 'SN-1', machineId: MACHINE })
    expect(res.serializedPart).toMatchObject({ id: 'new', serialNumber: 'SN-1' })
    await expect(serializeHandler(ev({ serialNumber: '' }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(serializeHandler(ev({ serialNumber: 'SN-2' }))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('maps lifecycle targets and condition edits onto POST /inventory/{id}/lifecycle', async () => {
    await lifecycleHandler(ev({ toState: 'in_machine', options: { machineId: MACHINE, notes: 'swap' } }))
    expect(backendFetch.mock.calls[0]![2].body).toEqual({ condition: 'Used', equipmentStatus: 'InMachine', machineId: MACHINE, notes: 'swap' })
    await expect(lifecycleHandler(ev({ toState: 'in_machine', options: {} }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(lifecycleHandler(ev({ toState: 'melt' }))).rejects.toMatchObject({ statusCode: 400 })

    await patchHandler(ev({ condition: 'donor' }))
    expect(backendFetch.mock.calls.at(-1)![2].body).toEqual({ condition: 'Donor' })
    await expect(patchHandler(ev({ resellPriceOverrideEur: 3 }))).rejects.toMatchObject({ statusCode: 501 })
  })

  it('reads the part\'s ledger as audit records, and the inspector shows quantity before and after', async () => {
    backendFetch.mockImplementation(async (_e: unknown, path: string) => path.endsWith('/usage') ? [record] : item)
    const res: any = await partAuditHandler(ev(undefined))
    expect(backendFetch.mock.calls.map(c => c[1])).toContain(`inventory/${ID}/usage`)
    expect(res.auditLog[0]).toMatchObject({ partIdentifier: 'STK-1', action: 'use_part' })
    expect(ledgerRowToAuditLog(res.auditLog[0])).toMatchObject({ previousQuantity: 4, newQuantity: 2, performedBy: 'tess' })
  })
})
