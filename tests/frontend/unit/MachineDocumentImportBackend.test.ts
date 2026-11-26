import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'

// Machine document import: the BFF parses the document and maps it to the backend's
// POST /api/v1/inventory/machine-import (stable part external ids); the modal previews a dry run first.
const backendFetch = vi.hoisted(() => vi.fn())
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/authz', () => ({ requirePolicy: vi.fn(async () => ({ id: 'u', role: 'engineering_admin' })) }))

import handler from '../../../src/frontend/web/server/api/inventory/machine-import.post'
import {
  buildMachineImportRequest,
  MACHINE_IMPORT_MAX_DOCUMENT_CHARS,
  MACHINE_IMPORT_MAX_PARTS,
  MACHINE_IMPORT_TIMEOUT_MS,
  externalIdSegment,
  importSource,
  parseMachineDocument,
  toImportParts
} from '../../../src/frontend/web/server/utils/machineDocumentImport'
import MachineDocumentImportModal from '../../../src/frontend/web/app/components/inventory/MachineDocumentImportModal.vue'

const IPC_DOC = `Here is the BOM:
\`\`\`json
[
  {
    "name": "Beckhoff C6030 Industrial PC",
    "category": "Hardware",
    "manufacturer": "Beckhoff Automation",
    "modelNumber": "C6030-0060",
    "serialNumber": "SN-IPC-1",
    "quantity": 1,
    "location": "Cabinet A1",
    "childComponents": [
      { "name": "TwinCAT 3 Runtime", "category": "Software", "version": "3.1.4026" },
      { "name": "240GB Industrial SSD", "manufacturer": "Innodisk" }
    ]
  },
  { "name": "Festo Valve Terminal", "manufacturer": "Festo", "modelNumber": "CPX-M", "quantity": 4 },
  { "name": "Festo Valve Terminal", "manufacturer": "Festo", "modelNumber": "CPX-M", "quantity": 2 },
  { "id": "ERP-77", "name": "Cognex Camera", "manufacturer": "Cognex" }
]
\`\`\``

function ev(body: unknown) {
  const url = '/api/inventory/machine-import'
  return { method: 'POST', context: {}, headers: new Headers(), node: { req: { method: 'POST', url, headers: {} }, res: {} }, path: url, _requestBody: JSON.stringify(body) } as any
}

const dryRunResult = {
  dryRun: true, machinesCreated: 0, machinesUpdated: 0, machinesUnchanged: 1, partsCreated: 1, partsUpdated: 1, partsUnchanged: 0,
  machines: [{
    externalId: 'ERP-4711', action: 'Unchanged', machineId: '10101010-1010-4010-8010-101010101010', matchedBy: 'ExternalId', externalIdAdopted: false, name: 'OP10 CNC',
    parts: [
      { externalId: 'beckhoff-automation-c6030-0060', parentExternalId: null, action: 'Update', partId: '20202020-2020-4020-8020-202020202020', name: 'Beckhoff C6030 Industrial PC', category: 'Hardware' },
      { externalId: 'beckhoff-automation-c6030-0060/twincat-3-runtime', parentExternalId: 'beckhoff-automation-c6030-0060', action: 'Create', partId: null, name: 'TwinCAT 3 Runtime', category: 'Software' }
    ]
  }]
}

describe('machine document parsing and mapping', () => {
  it('reads fenced LLM JSON with children, versions and the document\'s own ids', () => {
    const items = parseMachineDocument(IPC_DOC)
    expect(items).toHaveLength(4)
    expect(items[0]!.childComponents).toHaveLength(2)
    expect(items[0]!.childComponents![0]).toMatchObject({ name: 'TwinCAT 3 Runtime', category: 'Software', version: '3.1.4026', manufacturer: 'Beckhoff Automation' })
    expect(items[3]!.externalId).toBe('ERP-77')
  })

  it('reads an unclosed fence followed by a long whitespace run in linear time (no regex backtracking, r10 D-1)', () => {
    const started = performance.now()
    expect(parseMachineDocument('```' + ' '.repeat(2_000) + 'x')).toEqual([])
    expect(parseMachineDocument('```json' + '\n'.repeat(200_000) + ' '.repeat(200_000))).toEqual([])
    expect(performance.now() - started).toBeLessThan(250)
  })

  it('takes the first fenced block, with or without the json tag', () => {
    expect(parseMachineDocument('Here you go:\n```\n[{"name":"PLC","manufacturer":"Siemens"}]\n```\nand ```[]```')
      .map(i => i.name)).toEqual(['PLC'])
  })

  it('reads BOM text lines when the content is not JSON', () => {
    const items = parseMachineDocument('# cabinet A\nSiemens S7-1500 PLC | Siemens | 2 | Cabinet 1\nTwinCAT 3 licence; Beckhoff\nno manufacturer here')
    expect(items.map(i => [i.name, i.manufacturer, i.quantity, i.category])).toEqual([
      ['Siemens S7-1500 PLC', 'Siemens', 2, 'Hardware'],
      ['TwinCAT 3 licence', 'Beckhoff', 1, 'Software']
    ])
  })

  it('derives stable external ids: own id, else manufacturer + model; repeats numbered; children under their parent', () => {
    expect(toImportParts([{ name: 'Innodisk 240GB SSD', manufacturer: 'Innodisk', category: 'Hardware', quantity: 1 }])[0]!.externalId).toBe('innodisk-240gb-ssd')
    const parts = toImportParts(parseMachineDocument(IPC_DOC))
    expect(parts.map(p => p.externalId)).toEqual([
      'beckhoff-automation-c6030-0060',
      'festo-cpx-m',
      'festo-cpx-m-2',
      'ERP-77'
    ])
    expect(parts[0]!.children.map(c => c.externalId)).toEqual([
      'beckhoff-automation-c6030-0060/beckhoff-automation-twincat-3-runtime',
      'beckhoff-automation-c6030-0060/innodisk-240gb-industrial-ssd'
    ])
    // Same document, same ids: a repeated import updates instead of duplicating.
    expect(toImportParts(parseMachineDocument(IPC_DOC))).toEqual(parts)
    // Category-specific fields only: version for software, model for hardware.
    expect(parts[0]!.children[0]).toMatchObject({ category: 'Software', version: '3.1.4026', modelNumber: undefined })
    expect(parts[1]).toMatchObject({ quantity: 4, modelNumber: 'CPX-M' })
  })

  it('keeps ids and fields inside the backend limits', () => {
    expect(externalIdSegment('Ünïcödé  Pärt / X')).toBe('unicode-part-x')
    expect(externalIdSegment('x'.repeat(300)).length).toBeLessThanOrEqual(90)
    const [part] = toImportParts([{ name: 'a\u0007b', category: 'Hardware', manufacturer: 'M'.repeat(250), quantity: 0, childComponents: [{ name: 'c'.repeat(300), category: 'Hardware', manufacturer: '', quantity: 1 }] }])
    expect(part!.name).toBe('a b')
    expect(part!.manufacturer!.length).toBe(200)
    expect(part!.quantity).toBe(1)
    expect(part!.children[0]!.externalId.length).toBeLessThanOrEqual(200)
    expect(importSource('ChatGPT 4o!')).toBe('chatgpt_4o')
    expect(importSource('')).toBe('document')
  })

  it('builds the MachineImportRequestDto for one machine', () => {
    const req = buildMachineImportRequest({ machine: { externalId: ' ERP-4711 ', name: 'OP10 CNC', machineType: 'CNC' }, items: parseMachineDocument(IPC_DOC), source: 'chatgpt', dryRun: true })
    expect(req).toMatchObject({ dryRun: true, source: 'chatgpt', machines: [{ externalId: 'ERP-4711', name: 'OP10 CNC', machineType: 'CNC' }] })
    expect(req.machines[0]!.parts).toHaveLength(4)
  })
})

describe('POST /api/inventory/machine-import (BFF)', () => {
  beforeEach(() => {
    backendFetch.mockReset()
    backendFetch.mockImplementation(async () => dryRunResult)
  })

  it('proxies the parsed document to POST inventory/machine-import with dryRun', async () => {
    const res: any = await handler(ev({ machine: { externalId: 'ERP-4711', name: 'OP10 CNC' }, rawContent: IPC_DOC, source: 'chatgpt', dryRun: true }))
    expect(backendFetch).toHaveBeenCalledTimes(1)
    const [, path, opts] = backendFetch.mock.calls[0]!
    expect(path).toBe('inventory/machine-import')
    expect(opts.method).toBe('POST')
    expect(opts.body.dryRun).toBe(true)
    expect(opts.body.machines[0].parts[0].children).toHaveLength(2)
    expect(res).toMatchObject({ success: true, partCount: 6, dryRun: true, partsCreated: 1 })
  })

  it('sends dryRun false unless asked for a preview', async () => {
    await handler(ev({ machine: { externalId: 'ERP-4711', name: 'OP10 CNC' }, rawContent: IPC_DOC }))
    expect(backendFetch.mock.calls[0]![2].body.dryRun).toBe(false)
  })

  it('rejects a request without machine external id or without parts, before the backend', async () => {
    await expect(handler(ev({ machine: { name: 'OP10' }, rawContent: IPC_DOC }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(handler(ev({ machineId: 'mach-op10', machineName: 'OP10', rawContent: IPC_DOC }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(handler(ev({ machine: { externalId: 'E', name: 'OP10' }, rawContent: 'nothing parseable' }))).rejects.toMatchObject({ statusCode: 400 })
    expect(backendFetch).not.toHaveBeenCalled()
  })

  it('targets an existing machine by machineId: the name may be left out', async () => {
    const machineId = '30303030-3030-4030-8030-303030303030'
    await handler(ev({ machine: { machineId, externalId: 'OP10', name: '' }, rawContent: IPC_DOC, dryRun: true }))
    expect(backendFetch.mock.calls[0]![2].body.machines[0]).toMatchObject({ machineId, externalId: 'OP10', name: '' })
    await expect(handler(ev({ machine: { machineId: 'op10', externalId: 'OP10' }, rawContent: IPC_DOC }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(handler(ev({ machine: { machineId }, rawContent: IPC_DOC }))).rejects.toMatchObject({ statusCode: 400 })
    expect(backendFetch).toHaveBeenCalledTimes(1)
  })

  it('keeps a backend 409 (the machine has another external id) as a 409', async () => {
    backendFetch.mockRejectedValueOnce(Object.assign(new Error('conflict'), { statusCode: 409 }))
    await expect(handler(ev({ machine: { machineId: '30303030-3030-4030-8030-303030303030', externalId: 'E', name: '' }, rawContent: IPC_DOC }))).rejects.toMatchObject({ statusCode: 409 })
  })

  it('gives the backend import a longer timeout than the default backend call', async () => {
    await handler(ev({ machine: { externalId: 'ERP-4711', name: 'OP10 CNC' }, rawContent: IPC_DOC, dryRun: true }))
    expect(backendFetch.mock.calls[0]![2].timeoutMs).toBe(MACHINE_IMPORT_TIMEOUT_MS)
    const actual = await vi.importActual<typeof import('../../../src/frontend/web/server/utils/backendFetch')>('../../../src/frontend/web/server/utils/backendFetch')
    expect(MACHINE_IMPORT_TIMEOUT_MS).toBeGreaterThan(actual.BACKEND_FETCH_TIMEOUT_MS)
  })

  it('refuses an oversized document or too many parts with 413, before the backend', async () => {
    const huge = 'x'.repeat(MACHINE_IMPORT_MAX_DOCUMENT_CHARS + 1)
    await expect(handler(ev({ machine: { externalId: 'E', name: 'OP10' }, rawContent: huge }))).rejects.toMatchObject({ statusCode: 413 })
    const parsedItems = Array.from({ length: MACHINE_IMPORT_MAX_PARTS + 1 }, (_, i) => ({ name: `Sensor ${i}`, manufacturer: 'Sick', category: 'Hardware', quantity: 1 }))
    const err: any = await handler(ev({ machine: { externalId: 'E', name: 'OP10' }, parsedItems })).catch(e => e)
    expect(err.statusCode).toBe(413)
    expect(err.statusMessage).toContain(`at most ${MACHINE_IMPORT_MAX_PARTS}`)
    expect(backendFetch).not.toHaveBeenCalled()
  })

  it('keeps a backend 400 (invalid import) as a 400', async () => {
    backendFetch.mockRejectedValueOnce(Object.assign(new Error('bad'), { statusCode: 400, data: { message: 'The machine import is invalid; nothing was imported.', details: 'machines[0].parts[0].name: is required' } }))
    await expect(handler(ev({ machine: { externalId: 'E', name: 'OP10' }, rawContent: IPC_DOC }))).rejects.toMatchObject({ statusCode: 400 })
  })
})

describe('MachineDocumentImportModal: dry-run preview before the import', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  beforeEach(() => {
    fetchMock = vi.fn(async (url: string, opts?: any) => {
      if (url === '/api/inventory/indexing') return { success: true, machines: [{ id: 'm-1', name: 'OP10 CNC', externalId: 'ERP-4711' }, { id: 'm-2', name: 'OP20', externalId: null }] }
      if (url === '/api/inventory/machine-import' && opts?.body?.machine?.machineId === 'm-2') {
        return { ...dryRunResult, machines: [{ ...dryRunResult.machines[0], externalId: opts.body.machine.externalId, machineId: 'm-2', name: 'OP20', matchedBy: 'MachineId', externalIdAdopted: true }] }
      }
      if (url === '/api/inventory/machine-import') return opts?.body?.dryRun ? dryRunResult : { ...dryRunResult, dryRun: false }
      return {}
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => vi.unstubAllGlobals())

  const importCalls = () => fetchMock.mock.calls.filter(c => c[0] === '/api/inventory/machine-import')

  it('searches existing machines (with or without external id) and previews before importing', async () => {
    const wrapper = mount(MachineDocumentImportModal, { props: { open: true } })
    await flushPromises()
    expect(wrapper.findAll('[data-testid="machine-import-match"]').map(o => o.text())).toEqual(['OP10 CNCERP-4711', 'OP20no external id'])
    await wrapper.get('[data-testid="machine-import-search"]').setValue('erp-47')
    const matches = wrapper.findAll('[data-testid="machine-import-match"]')
    expect(matches).toHaveLength(1)
    await matches[0]!.trigger('click')
    expect(wrapper.get('[data-testid="machine-import-selected"]').text()).toContain('external id ERP-4711')
    expect(wrapper.find('[data-testid="machine-import-external-id"]').exists()).toBe(false) // it has one
    expect(wrapper.find('[data-testid="machine-import-confirm"]').exists()).toBe(false)

    await wrapper.get('[data-testid="machine-import-preview-button"]').trigger('click')
    await flushPromises()
    expect(importCalls()).toHaveLength(1)
    expect(importCalls()[0]![1].body).toMatchObject({ dryRun: true, machine: { machineId: 'm-1', externalId: 'ERP-4711', name: '' } })

    const preview = wrapper.get('[data-testid="machine-import-preview"]')
    expect(preview.text()).toContain('1 new · 1 updated · 0 unchanged')
    expect(wrapper.get('[data-testid="machine-import-machine-action"]').text()).toBe('Unchanged')
    expect(wrapper.get('[data-testid="machine-import-target-summary"]').text()).toBe('Existing machine (found by external id).')
    const rows = wrapper.findAll('[data-testid="machine-import-part"]')
    expect(rows.map(r => r.text().includes('Update') || r.text().includes('Create'))).toEqual([true, true])
    expect(rows[1]!.classes()).toContain('ml-5') // the child under its parent

    await wrapper.get('[data-testid="machine-import-confirm"]').trigger('click')
    await flushPromises()
    expect(importCalls()).toHaveLength(2)
    expect(importCalls()[1]![1].body.dryRun).toBe(false)
    expect(wrapper.emitted('imported')).toHaveLength(1)
    expect(wrapper.emitted('update:open')![0]).toEqual([false])
  })

  it('gives a machine without external id one to adopt, and the preview says so', async () => {
    const wrapper = mount(MachineDocumentImportModal, { props: { open: true } })
    await flushPromises()
    await wrapper.findAll('[data-testid="machine-import-match"]')[1]!.trigger('click')
    const externalId = wrapper.get('[data-testid="machine-import-external-id"]')
    expect((externalId.element as HTMLInputElement).value).toBe('OP20') // suggested from its identifier
    await externalId.setValue('ERP-0020')
    await wrapper.get('[data-testid="machine-import-preview-button"]').trigger('click')
    await flushPromises()
    expect(importCalls()[0]![1].body.machine).toEqual({ machineId: 'm-2', externalId: 'ERP-0020', name: '' })
    expect(wrapper.get('[data-testid="machine-import-target-summary"]').text()).toBe('Existing machine (selected): it takes the external id ERP-0020.')
  })

  it('drops the preview when the document changes, so the import always matches what was previewed', async () => {
    const wrapper = mount(MachineDocumentImportModal, { props: { open: true } })
    await flushPromises()
    await wrapper.get('[data-testid="machine-import-mode-new"]').trigger('click')
    await wrapper.get('[data-testid="machine-import-external-id"]').setValue('ERP-NEW-1')
    await wrapper.get('[data-testid="machine-import-name"]').setValue('New Cell')
    await wrapper.get('[data-testid="machine-import-preview-button"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="machine-import-confirm"]').exists()).toBe(true)

    await wrapper.get('textarea').setValue('Siemens S7-1500 PLC | Siemens | 1 | Cabinet 1')
    expect(wrapper.find('[data-testid="machine-import-confirm"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="machine-import-preview"]').exists()).toBe(false)
  })

  it('cannot preview without a picked machine, or a new machine without external id and name', async () => {
    const wrapper = mount(MachineDocumentImportModal, { props: { open: true } })
    await flushPromises()
    expect(wrapper.get('[data-testid="machine-import-preview-button"]').attributes('disabled')).toBeDefined()
    await wrapper.get('[data-testid="machine-import-mode-new"]').trigger('click')
    await wrapper.get('[data-testid="machine-import-name"]').setValue('New Cell')
    expect(wrapper.get('[data-testid="machine-import-preview-button"]').attributes('disabled')).toBeDefined()
  })
})
