import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount } from '@vue/test-utils'

// Template instance numbers are reserved atomically in the backend
// (POST /api/v1/parts-catalogue/asset-templates/{id}/next-identifier -> { identifier, counter }),
// never counted in the BFF (`template.sequentialCounter++`) or guessed in the intake forms.
const backendFetch = vi.hoisted(() => vi.fn())
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/authz', () => ({ requirePolicy: vi.fn(async () => ({ id: 'u', role: 'engineering_admin' })) }))

import { createBackendPart, intakeIdentifier } from '../../../src/frontend/web/server/utils/inventoryIntake'
import { toInventoryPart } from '../../../src/frontend/web/server/utils/inventoryBackend'
import { templateInstances } from '../../../src/frontend/web/server/utils/partsCatalogueBackend'
import serializeHandler from '../../../src/frontend/web/server/api/inventory/parts/[id]/serialize-on-use.post'
import LogPartModal from '../../../src/frontend/web/app/components/inventory/LogPartModal.vue'
import type { AssetTemplateDefinition } from '../../../src/frontend/web/app/types/inventory'
import { pickSearchable } from './helpers/choiceControls'

const ID = 'c1b15015-cff1-5825-8ed4-6dfe1627ab63'
const NEW_UNIT = '30303030-3030-4030-8030-303030303030'
const MACHINE = '10101010-1010-4010-8010-101010101010'
const event = { context: {}, headers: new Headers() } as any
const refs = { manufacturers: [], suppliers: [] }

function ev(body: unknown) {
  const url = `/api/inventory/parts/${ID}/serialize-on-use`
  return { method: 'POST', context: { params: { id: ID } }, headers: new Headers(), node: { req: { method: 'POST', url, headers: {} }, res: {} }, path: url, _requestBody: JSON.stringify(body) } as any
}

const paths = () => backendFetch.mock.calls.map(c => `${c[2]?.method || 'GET'} ${c[1]}`)

beforeEach(() => {
  backendFetch.mockReset()
  backendFetch.mockImplementation(async (_e: unknown, path: string, opts: any) => {
    if (path.endsWith('/next-identifier')) return { identifier: 'IPC-0105', counter: 105 }
    if (path === 'inventory') return { id: 'p-1', name: opts.body.name, isStockItem: false, equipmentStatus: 'InStorage', condition: 'New' }
    if (path.endsWith('/serialize')) return { item: { id: ID, name: 'STK-1', isStockItem: true, stockQuantity: 1 }, record: { id: 'r', inventoryItemId: ID, kind: 'Serialize', quantityDelta: -1 }, serializedItem: { id: NEW_UNIT, name: 'STK-1-S1', serialNumber: 'SN-1' } }
    throw new Error(`unexpected ${path}`)
  })
})

describe('log part from a template', () => {
  it('reserves the next identifier in the backend and names the new item with it', async () => {
    const part = await createBackendPart(event, { templateId: 'tmpl-ipc-controller', name: 'Beckhoff CX5140' }, refs)
    expect(paths()).toEqual(['POST parts-catalogue/asset-templates/tmpl-ipc-controller/next-identifier', 'POST inventory'])
    expect(backendFetch.mock.calls[1]![2].body.name).toBe('IPC-0105')
    expect(part.customIdentifier).toBe('IPC-0105')
  })

  it('keeps an identifier the user typed and reserves nothing', async () => {
    await createBackendPart(event, { templateId: 'tmpl-ipc-controller', customIdentifier: ' IPC-9000 ', name: 'x' }, refs)
    expect(paths()).toEqual(['POST inventory'])
    expect(backendFetch.mock.calls[0]![2].body.name).toBe('IPC-9000')
    expect(await intakeIdentifier(event, { name: 'no template' })).toBeUndefined()
  })
})

describe('serialize on use', () => {
  it('names the unit in the serialize call; the template number is the backend\'s (no templateId, no reservation, no rename)', async () => {
    const res: any = await serializeHandler(ev({ serialNumber: 'SN-1', machineId: MACHINE, templateId: 'tmpl-ipc-controller', name: 'Spare IPC' }))
    expect(paths()).toEqual([`POST inventory/${ID}/serialize`])
    const body = backendFetch.mock.calls[0]![2].body
    expect(body).toMatchObject({ serialNumber: 'SN-1', name: null, displayName: 'Spare IPC' })
    expect(body).not.toHaveProperty('templateId')
    expect(res.serializedPart).toMatchObject({ id: NEW_UNIT })
  })

  it('passes a typed identifier through as the unit name', async () => {
    await serializeHandler(ev({ serialNumber: 'SN-1', machineId: MACHINE, customIdentifier: ' IPC-9000 ' }))
    expect(paths()).toEqual([`POST inventory/${ID}/serialize`])
    expect(backendFetch.mock.calls[0]![2].body).toMatchObject({ name: 'IPC-9000', displayName: null })
  })
})

describe('the template link of backend parts', () => {
  const UUID = '40404040-4040-4040-8040-404040404040'

  it('is sent on create (catalogue key) and read back as templateUuid', async () => {
    await createBackendPart(event, { templateId: 'tmpl-ipc-controller', name: 'Beckhoff CX5140' }, refs)
    expect(backendFetch.mock.calls[1]![2].body.templateId).toBe('tmpl-ipc-controller')
    expect(toInventoryPart({ id: 'p-2', name: 'IPC-0001', templateId: UUID }).templateUuid).toBe(UUID)
    expect(toInventoryPart({ id: 'p-3', name: 'X' })).not.toHaveProperty('templateUuid')
  })

  it('makes backend parts template instances (with the catalogue key), before the BFF\'s own', () => {
    const template = { id: 'tmpl-ipc-controller', uuid: UUID } as AssetTemplateDefinition
    const linked = toInventoryPart({ id: 'p-2', name: 'IPC-0001', templateId: UUID })
    const other = toInventoryPart({ id: 'p-3', name: 'X', templateId: '50505050-5050-4050-8050-505050505050' })
    const legacy = { id: 'bff-1', customIdentifier: 'IPC-1001', templateId: 'tmpl-ipc-controller' } as any
    const instances = templateInstances(template, [linked, other], [legacy])
    expect(instances.map(p => [p.id, p.templateId])).toEqual([['p-2', 'tmpl-ipc-controller'], ['bff-1', 'tmpl-ipc-controller']])
    expect(templateInstances({ id: 'no-uuid' } as AssetTemplateDefinition, [linked], [])).toEqual([])
  })
})

describe('intake forms do not guess the next number', () => {
  const template: AssetTemplateDefinition = {
    id: 'tmpl-ipc-controller',
    name: 'Industrial PC Controller',
    topLevelCategory: 'Hardware',
    identifierPattern: 'IPC-{number}',
    sequentialCounter: 104,
    description: '',
    fixedFields: { manufacturer: 'Beckhoff Automation', category: 'Hardware', basePriceEur: 1000, specs: {} },
    instanceSpecificFieldsSchema: [],
    createdAt: '2026-01-01T00:00:00Z',
    updatedAt: '2026-01-01T00:00:00Z'
  } as AssetTemplateDefinition

  it('LogPartModal leaves the identifier empty and shows the pattern', async () => {
    const wrapper = mount(LogPartModal, { props: { open: true, templates: [template] } })
    await pickSearchable(wrapper, '[data-testid="log-part-template"]', '')
    const input = wrapper.findAll('input').find(i => (i.attributes('placeholder') || '').startsWith('Auto: IPC-####'))
    expect(input, 'identifier input with the pattern placeholder').toBeDefined()
    expect((input!.element as HTMLInputElement).value).toBe('')
    expect(wrapper.html()).not.toContain('IPC-0105')
  })
})
