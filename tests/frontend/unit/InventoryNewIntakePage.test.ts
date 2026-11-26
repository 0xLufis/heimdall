import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount } from '@vue/test-utils'
import { ref } from 'vue'
import InventoryNewPage from '../../../src/frontend/web/app/pages/dashboard/inventory/new.vue'
import type { AssetTemplateDefinition } from '../../../src/frontend/web/app/types/inventory'
import { pickSearchable } from './helpers/choiceControls'

const mockPush = vi.fn()

vi.stubGlobal('definePageMeta', vi.fn())
vi.stubGlobal('navigateTo', mockPush)
vi.stubGlobal('useRouter', () => ({
  push: mockPush
}))

const mockTemplates: AssetTemplateDefinition[] = [
  {
    id: 'tmpl-ipc-1',
    name: 'Siemens IPC Controller',
    topLevelCategory: 'Hardware',
    identifierPattern: 'IPC-{number}',
    sequentialCounter: 201,
    description: 'Industrial rackmount controller PC',
    fixedFields: {
      manufacturer: 'Siemens AG',
      supplier: 'Siemens Direct',
      category: 'Hardware',
      basePriceEur: 1800,
      specs: {
        Voltage: '24V DC',
        'Form Factor': '19-inch 2U Rack',
        'Bus Protocol': 'PROFINET'
      },
      defaultOwner: { type: 'organization', id: 'org-1', name: 'Plant Operations' }
    },
    instanceSpecificFieldsSchema: [
      { key: 'macAddress', label: 'MAC Address', type: 'string', required: true }
    ],
    createdAt: '2026-01-01T00:00:00Z',
    updatedAt: '2026-01-01T00:00:00Z'
  }
]

const mockLogPart = vi.fn().mockResolvedValue({ id: 'prt-new-1', name: 'Test Part' })
const mockBulkLogParts = vi.fn().mockResolvedValue([{ id: 'prt-batch-1' }, { id: 'prt-batch-2' }])

vi.mock('../../../src/frontend/web/app/composables/usePartsInventory', () => ({
  usePartsInventory: () => ({
    templates: ref(mockTemplates),
    indexedFields: ref({
      manufacturers: ['Siemens AG', 'Festo'],
      suppliers: ['Siemens Direct', 'Phoenix Contact'],
      categories: ['Hardware', 'Software'],
      locations: ['Crib A - Shelf 02', 'Crib B - Bin 04'],
      costCenters: ['CC-PROD-LINE-01'],
      machines: []
    }),
    fetchTemplates: vi.fn().mockResolvedValue(mockTemplates),
    fetchIndexedFields: vi.fn().mockResolvedValue({}),
    logPart: mockLogPart,
    bulkLogParts: mockBulkLogParts,
    loading: ref(false)
  })
}))

vi.mock('vue-sonner', () => ({
  toast: {
    success: vi.fn(),
    error: vi.fn(),
    info: vi.fn()
  }
}))

describe('Inventory New Intake Page (/dashboard/inventory/new)', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  const createWrapper = () => {
    return mount(InventoryNewPage, {
      global: {
        stubs: {
          NuxtLink: {
            props: ['to'],
            template: '<a :href="to"><slot /></a>'
          },
          Button: {
            template: '<button><slot /></button>'
          },
          Badge: {
            template: '<span><slot /></span>'
          },
          Input: {
            props: ['modelValue'],
            emits: ['update:modelValue'],
            template: '<input :value="modelValue" @input="$emit(\'update:modelValue\', $event.target.value)" />'
          },
          Label: {
            template: '<label><slot /></label>'
          }
        }
      }
    })
  }

  it('renders the page header with the way back to the registry (the breadcrumb is the layout\'s)', () => {
    const wrapper = createWrapper()
    const text = wrapper.text()

    expect(wrapper.findAll('h1')).toHaveLength(1)
    expect(text).toContain('Add inventory')
    expect(text).toContain('Back to Registry')
    // One breadcrumb per page: the layout's top bar, not a second row in the page.
    expect(text).not.toContain('Ingest New Asset')
  })

  it('renders mode switch buttons for Single Item Intake and Batch CSV / JSON Import', async () => {
    const wrapper = createWrapper()
    expect(wrapper.text()).toContain('Single Item Intake')
    expect(wrapper.text()).toContain('Batch CSV / JSON Import')

    // Initial state is Single Item Intake
    expect(wrapper.text()).toContain('Identity & Classification')
    expect(wrapper.text()).toContain('Storage Logistics & Stock Levels')

    // Switch to Batch mode
    const buttons = wrapper.findAll('button')
    const batchBtn = buttons.find(b => b.text().includes('Batch CSV / JSON Import'))
    expect(batchBtn).toBeDefined()
    await batchBtn?.trigger('click')

    expect(wrapper.text()).toContain('Batch Ingestion Payload')
    expect(wrapper.text()).toContain('Parser Diagnostics')
  })

  it('inherits specs and identifier pattern when selecting a blueprint template', async () => {
    const wrapper = createWrapper()

    expect(wrapper.find('[data-testid="intake-template"]').exists()).toBe(true)

    // Select Siemens IPC Controller template
    await pickSearchable(wrapper, '[data-testid="intake-template"]', 'Siemens IPC Controller')
    await wrapper.vm.$nextTick()

    const text = wrapper.text()
    expect(text).toContain('Siemens IPC Controller')
    expect(text).toContain('Template Instance Fields (Siemens IPC Controller)')
    expect(text).toContain('MAC Address')
  })

  it('validates required fields before allowing submission in single item intake', async () => {
    const wrapper = createWrapper()

    // Clear SKU and Name to trigger validation errors
    const inputs = wrapper.findAll('input')
    const skuInput = inputs.find(i => i.attributes('placeholder')?.includes('HW-1042'))
    const nameInput = inputs.find(i => i.attributes('placeholder')?.includes('KUKA'))

    if (skuInput) await skuInput.setValue('')
    if (nameInput) await nameInput.setValue('')
    await wrapper.vm.$nextTick()

    expect(wrapper.text()).toContain('Part Number / SKU is required.')
    expect(wrapper.text()).toContain('Asset name is required.')
  })

  it('supports loading sample batch data and parses JSON records correctly', async () => {
    const wrapper = createWrapper()

    // Switch to Batch mode
    const buttons = wrapper.findAll('button')
    const batchBtn = buttons.find(b => b.text().includes('Batch CSV / JSON Import'))
    await batchBtn?.trigger('click')

    // Click Load Sample button
    const loadSampleBtn = wrapper.findAll('button').find(b => b.text().includes('Load Sample'))
    expect(loadSampleBtn).toBeDefined()
    await loadSampleBtn?.trigger('click')
    await wrapper.vm.$nextTick()

    expect(wrapper.text()).toContain('3 Ready')
    expect(wrapper.text()).toContain('3 Records Detected')
    expect(wrapper.text()).toContain('Beckhoff CX5140 Modular Controller IPC')
  })

  // Template instance numbers are reserved atomically in the backend on save (next-identifier, see
  // AssetTemplateNextIdentifier.test.ts): the form shows the pattern and never a guessed number.
  it('does not guess the next template number: the identifier stays empty and is sent empty', async () => {
    const wrapper = createWrapper()
    const identifier = () => wrapper.findAll('input').find(i => /HW-1042|^Auto: /.test(i.attributes('placeholder') || ''))!
    await identifier().setValue('HW-TYPED-BEFORE')

    await pickSearchable(wrapper, '[data-testid="intake-template"]', 'Siemens IPC Controller')
    await wrapper.vm.$nextTick()

    expect(identifier().attributes('placeholder')).toBe('Auto: IPC-#### (next number reserved on save)')
    expect((identifier().element as HTMLInputElement).value).toBe('')
    // sequentialCounter is 201: neither it nor its successor is offered as the identifier.
    expect(wrapper.html()).not.toMatch(/IPC-0*20[12]/)

    const macInput = wrapper.findAll('input').find(i => /MAC Address/i.test(i.attributes('placeholder') || ''))
    if (macInput) await macInput.setValue('00:1B:1B:00:00:01')
    // A serialized unit needs its real serial number: none is made up on load (r9 B1).
    await wrapper.findAll('input').find(i => i.attributes('placeholder')?.includes('SN-2026-94812'))!.setValue('SN-REAL-2')
    await wrapper.findAll('button').find(b => b.text().includes('Ingest Asset to Registry'))!.trigger('click')
    await wrapper.vm.$nextTick()

    expect(mockLogPart).toHaveBeenCalledTimes(1)
    const payload = mockLogPart.mock.calls[0]![0]
    expect(payload.templateId).toBe('tmpl-ipc-1')
    expect(payload.customIdentifier).toBeUndefined()
  })

  it('successfully submits single item and navigates to /dashboard/inventory', async () => {
    const wrapper = createWrapper()

    // Populate required fields
    const inputs = wrapper.findAll('input')
    const skuInput = inputs.find(i => i.attributes('placeholder')?.includes('HW-1042'))
    const nameInput = inputs.find(i => i.attributes('placeholder')?.includes('KUKA'))

    const serialInput = inputs.find(i => i.attributes('placeholder')?.includes('SN-2026-94812'))
    if (skuInput) await skuInput.setValue('HW-9988')
    if (nameInput) await nameInput.setValue('Precision Servomotor Cell 1')
    // No serial number is made up on load (r9 B1): a serialized unit needs the real one.
    if (serialInput) await serialInput.setValue('SN-REAL-1')
    await wrapper.vm.$nextTick()

    // Find and trigger Ingest Asset button
    const submitBtn = wrapper.findAll('button').find(b => b.text().includes('Ingest Asset to Registry'))
    expect(submitBtn).toBeDefined()
    await submitBtn?.trigger('click')

    expect(mockLogPart).toHaveBeenCalled()
    await new Promise(r => setTimeout(r, 0))
    // The new part's page, not the list (r9 E6).
    expect(mockPush).toHaveBeenCalledWith('/dashboard/inventory/prt-new-1')
  })

  it('starts empty: no made-up location, supplier, price, specifications, identifier or serial number (r9 B1)', async () => {
    const wrapper = createWrapper()
    await wrapper.vm.$nextTick()
    const values = wrapper.findAll('input').map(i => (i.element as HTMLInputElement).value)
    for (const invented of ['Crib A - Shelf 02', 'Phoenix Contact Fast Supply', '450', '24V DC', 'DIN Rail 35mm', 'Generic OEM']) {
      expect(values).not.toContain(invented)
    }
    expect(values.some(v => /^SN-\d{4}-\d{6}$/.test(v) || /^(HW|SW|SP)-\d{4}$/.test(v))).toBe(false)
    expect(wrapper.find('[data-testid="intake-specs-not-stored"]').exists()).toBe(true)

    const inputs = wrapper.findAll('input')
    await inputs.find(i => i.attributes('placeholder')?.includes('HW-1042'))!.setValue('NOZ-08')
    await inputs.find(i => i.attributes('placeholder')?.includes('KUKA'))!.setValue('Nozzle 0.8 mm')
    await inputs.find(i => i.attributes('placeholder')?.includes('SN-2026-94812'))!.setValue('SN-1')
    await wrapper.findAll('button').find(b => b.text().includes('Ingest Asset to Registry'))!.trigger('click')
    const payload = mockLogPart.mock.calls[0]![0]
    expect(payload.manufacturer).toBeUndefined()
    expect(payload.supplier).toBeUndefined()
    expect(payload.location).toBe('')
    expect(payload.priceEur).toBe(0)
  })
})
