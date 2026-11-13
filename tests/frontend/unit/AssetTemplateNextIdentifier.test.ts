import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount } from '@vue/test-utils'

// Template instance numbers are reserved atomically in the backend
// (POST /api/v1/parts-catalogue/asset-templates/{id}/next-identifier -> { identifier, counter }),
// never counted in the BFF (`template.sequentialCounter++`) or guessed in the intake forms.
const backendFetch = vi.hoisted(() => vi.fn())
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/authz', () => ({ requirePolicy: vi.fn(async () => ({ id: 'u', role: 'engineering_admin' })) }))

import { createBackendPart, intakeIdentifier } from '../../../src/frontend/web/server/utils/inventoryIntake'
import serializeHandler from '../../../src/frontend/web/server/api/inventory/parts/[id]/serialize-on-use.post'
import LogPartModal from '../../../src/frontend/web/app/components/inventory/LogPartModal.vue'
import type { AssetTemplateDefinition } from '../../../src/frontend/web/app/types/inventory'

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
    if (path === `inventory/${NEW_UNIT}`) return { id: NEW_UNIT, name: opts.body.name, serialNumber: 'SN-1' }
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
  it('names the split-off unit with the template\'s next identifier, reserved after the split succeeded', async () => {
    const res: any = await serializeHandler(ev({ serialNumber: 'SN-1', machineId: MACHINE, templateId: 'tmpl-ipc-controller' }))
    expect(paths()).toEqual([
      `POST inventory/${ID}/serialize`,
      'POST parts-catalogue/asset-templates/tmpl-ipc-controller/next-identifier',
      `PUT inventory/${NEW_UNIT}`
    ])
    expect(backendFetch.mock.calls[2]![2].body).toEqual({ name: 'IPC-0105' })
    expect(res.serializedPart).toMatchObject({ id: NEW_UNIT, customIdentifier: 'IPC-0105' })
  })

  it('reserves nothing without a template (and does not rename the unit)', async () => {
    await serializeHandler(ev({ serialNumber: 'SN-1', machineId: MACHINE }))
    expect(paths()).toEqual([`POST inventory/${ID}/serialize`])
  })

  it('reserves nothing when the split fails', async () => {
    backendFetch.mockImplementationOnce(async () => { throw Object.assign(new Error('short'), { statusCode: 409 }) })
    await expect(serializeHandler(ev({ serialNumber: 'SN-1', machineId: MACHINE, templateId: 'tmpl-ipc-controller' }))).rejects.toMatchObject({ statusCode: 409 })
    expect(paths()).toEqual([`POST inventory/${ID}/serialize`])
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
    await wrapper.find('select').setValue('tmpl-ipc-controller')
    const input = wrapper.findAll('input').find(i => (i.attributes('placeholder') || '').startsWith('Auto: IPC-####'))
    expect(input, 'identifier input with the pattern placeholder').toBeDefined()
    expect((input!.element as HTMLInputElement).value).toBe('')
    expect(wrapper.html()).not.toContain('IPC-0105')
  })
})
