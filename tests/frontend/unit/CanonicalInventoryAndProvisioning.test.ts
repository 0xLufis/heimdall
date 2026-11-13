import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount } from '@vue/test-utils'
import { partsInventoryStore } from '../../../src/frontend/web/server/utils/partsInventoryStore'
import {
  getCanonicalInventoryTemplates,
  getCanonicalInventoryParts,
  getCanonicalMachineSpareParts,
  getCanonicalInventoryAuditLogs
} from '../../../src/frontend/web/server/utils/datasetLoader'
import PartProvisioningStation from '../../../src/frontend/web/app/components/inventory/PartProvisioningStation.vue'
import AssetTemplatesManager from '../../../src/frontend/web/app/components/inventory/AssetTemplatesManager.vue'
import CreateEditTemplateModal from '../../../src/frontend/web/app/components/inventory/CreateEditTemplateModal.vue'
import type { InventoryPart, AssetTemplateDefinition } from '../../../src/frontend/web/app/types/inventory'


vi.stubGlobal('$fetch', vi.fn().mockImplementation((url: string) => {
  if (url.includes('/api/inventory/indexing')) {
    return Promise.resolve({
      machines: [
        { id: 'mch-101', name: 'KUKA Robot Cell Alpha' },
        { id: 'mch-102', name: 'CNC Milling Center 4' }
      ],
      costCenters: [
        { id: 'cc-1', code: 'CC-AUTO-01', name: 'Automation Floor' }
      ]
    })
  }
  return Promise.resolve([])
}))

describe('Canonical Inventory Dataset & Store Architecture', () => {
  beforeEach(() => {
    partsInventoryStore.resetToSeed()
  })

  it('loads canonical dataset correctly from datasetLoader fixtures', () => {
    const templates = getCanonicalInventoryTemplates()
    const parts = getCanonicalInventoryParts()
    const spareParts = getCanonicalMachineSpareParts()
    const auditLogs = getCanonicalInventoryAuditLogs()

    expect(templates.length).toBeGreaterThanOrEqual(8)
    expect(parts.length).toBeGreaterThanOrEqual(12)
    expect(spareParts.length).toBeGreaterThanOrEqual(4)
    expect(auditLogs.length).toBeGreaterThanOrEqual(2)

    // Verify key canonical identifiers exist
    expect(templates.some(t => t.id === 'tmpl-ipc-controller')).toBe(true)
    expect(templates.some(t => t.id === 'tmpl-vision-sensor')).toBe(true)
    expect(parts.some(p => p.customIdentifier === 'IPC-1001')).toBe(true)
    expect(parts.some(p => p.customIdentifier === 'FST-VLV-M5')).toBe(true)
  })

  it('initializes partsInventoryStore with the canonical parts (catalogues are the backend\'s)', () => {
    const { parts: allParts } = partsInventoryStore.getAllParts({})
    expect(allParts.length).toBeGreaterThanOrEqual(12)
    expect((partsInventoryStore as any).getTemplates).toBeUndefined()
    expect((partsInventoryStore as any).getMachineSpareParts).toBeUndefined()
    expect((partsInventoryStore as any).getSuppliers).toBeUndefined()

    // Check scalar floating min quantity propagation on canonical parts
    const ipcPart = allParts.find(p => p.customIdentifier === 'IPC-1001')
    expect(ipcPart).toBeDefined()
    expect(ipcPart?.minQuantityScalar).toBeDefined()
    expect(ipcPart?.effectiveMinQuantity).toBeDefined()
  })
})

describe('PartProvisioningStation Component', () => {
  const sampleParts: InventoryPart[] = [
    {
      id: 'prt-prov-1',
      customIdentifier: 'IPC-1001',
      name: 'Beckhoff CX5140 Modular Controller IPC',
      category: 'Hardware',
      trackingType: 'serialized',
      condition: 'new',
      operationalState: 'working',
      manufacturer: { name: 'Beckhoff Automation' },
      owner: { type: 'organization', id: 'org-root', name: 'Heimdall Manufacturing Org' },
      location: 'Warehouse Central / Rack 2',
      priceEur: 2850,
      estimatedResellPriceEur: 2850,
      quantity: 1,
      minQuantity: 1,
      minQuantityScalar: 1.5,
      effectiveMinQuantity: 1.5,
      stockAlertStatus: 'optimal',
      createdAt: '2026-02-01T00:00:00Z',
      updatedAt: '2026-02-01T00:00:00Z'
    },
    {
      id: 'prt-prov-2',
      customIdentifier: 'FST-VLV-M5',
      name: 'Festo Compact Solenoid Valve',
      category: 'Hardware',
      trackingType: 'bulk',
      condition: 'new',
      operationalState: 'working',
      manufacturer: { name: 'Festo' },
      owner: { type: 'organization', id: 'org-root', name: 'Heimdall Manufacturing Org' },
      location: 'Warehouse Central / Bin 18',
      priceEur: 85,
      estimatedResellPriceEur: 85,
      quantity: 15,
      minQuantity: 5,
      minQuantityScalar: 1.2,
      effectiveMinQuantity: 6.0,
      stockAlertStatus: 'optimal',
      createdAt: '2026-02-01T00:00:00Z',
      updatedAt: '2026-02-01T00:00:00Z'
    },
    {
      id: 'prt-prov-3',
      templateId: 'tmpl-ipc-controller',
      customIdentifier: 'IPC-ON-USE-01',
      name: 'Advantech Modular IPC Box',
      trackingType: 'bulk',
      serializeOnUse: true,
      condition: 'new',
      operationalState: 'working',
      owner: { type: 'organization', id: 'org-root', name: 'Heimdall Manufacturing Org' },
      location: 'Bin 4',
      priceEur: 320,
      estimatedResellPriceEur: 320,
      quantity: 5,
      minQuantity: 2,
      minQuantityScalar: 1.0,
      effectiveMinQuantity: 2.0,
      stockAlertStatus: 'optimal',
      createdAt: '2026-02-01T00:00:00Z',
      updatedAt: '2026-02-01T00:00:00Z'
    }
  ]

  it('renders part catalog and allows selecting a part into the workstation', async () => {
    const wrapper = mount(PartProvisioningStation, {
      props: {
        parts: sampleParts
      },
      global: {
        stubs: {
          Button: { template: '<button><slot /></button>' },
          Input: {
            props: ['modelValue'],
            emits: ['update:modelValue'],
            template: '<input :value="modelValue" @input="$emit(\'update:modelValue\', $event.target.value)" />'
          },
          Label: { template: '<label><slot /></label>' }
        }
      }
    })

    expect(wrapper.text()).toContain('Part Provisioning & Floor Workstation')
    // Defaults to bulk stock view: shows bulk parts
    expect(wrapper.text()).toContain('FST-VLV-M5')

    // Switch to All Parts filter
    const buttons = wrapper.findAll('button')
    const allPartsBtn = buttons.find(b => b.text().includes('All Parts'))
    await allPartsBtn?.trigger('click')

    expect(wrapper.text()).toContain('IPC-1001')
    expect(wrapper.text()).toContain('FST-VLV-M5')

    // Click on IPC-1001 to select into active workstation
    const partCards = wrapper.findAll('.cursor-pointer')
    const ipcCard = partCards.find(c => c.text().includes('IPC-1001'))
    await ipcCard?.trigger('click')

    expect(wrapper.text()).toContain('Beckhoff CX5140 Modular Controller IPC')
    expect(wrapper.text()).toContain('Mandatory Cost Center Allocation')
  })

  it('automatically activates Serialize-on-Use workflow when part with serializeOnUse is selected', async () => {
    const wrapper = mount(PartProvisioningStation, {
      props: {
        parts: sampleParts
      },
      global: {
        stubs: {
          Button: { template: '<button><slot /></button>' },
          Input: {
            props: ['modelValue'],
            emits: ['update:modelValue'],
            template: '<input :value="modelValue" @input="$emit(\'update:modelValue\', $event.target.value)" />'
          },
          Label: { template: '<label><slot /></label>' }
        }
      }
    })

    // Switch to All Parts
    const buttons = wrapper.findAll('button')
    const allPartsBtn = buttons.find(b => b.text().includes('All Parts'))
    await allPartsBtn?.trigger('click')

    // Click on IPC-ON-USE-01
    const partCards = wrapper.findAll('.cursor-pointer')
    const onUseCard = partCards.find(c => c.text().includes('IPC-ON-USE-01'))
    await onUseCard?.trigger('click')

    const vm = wrapper.vm as any
    expect(vm.isSerializeOnUse).toBe(true)
    expect(wrapper.text()).toContain('Serialize on Use')
    expect(wrapper.text()).toContain('Machine Allocation (Mandatory Machine OR Reason)')
    // The unit can be named up front (sent with the split, no rename afterwards).
    const identifier = wrapper.get('[data-testid="serialize-unit-identifier"]')
    expect(identifier.attributes('placeholder')).toBe('Defaults to IPC-ON-USE-01')
    // A part logged from a template (backend link): the backend numbers the unit from it.
    await wrapper.setProps({ parts: sampleParts.map(p => p.id === 'prt-prov-3' ? { ...p, templateUuid: '40404040-4040-4040-8040-404040404040' } : p) })
    vm.selectPart({ ...sampleParts[2]!, templateUuid: '40404040-4040-4040-8040-404040404040' })
    await wrapper.vm.$nextTick()
    expect(wrapper.get('[data-testid="serialize-unit-identifier"]').attributes('placeholder')).toBe('Defaults to the next number of its template')
  })

  it('enforces mandatory cost center tagging with OR relation (not AND)', async () => {
    const wrapper = mount(PartProvisioningStation, {
      props: {
        parts: sampleParts,
        preselectedPartId: 'prt-prov-2'
      },
      global: {
        stubs: {
          Button: { template: '<button><slot /></button>' },
          Input: {
            props: ['modelValue'],
            emits: ['update:modelValue'],
            template: '<input :value="modelValue" @input="$emit(\'update:modelValue\', $event.target.value)" />'
          },
          Label: { template: '<label><slot /></label>' }
        }
      }
    })

    // Initially all cost center fields are empty: tag is required
    expect(wrapper.text()).toContain('Tag Required (OR)')

    // 1. Only prodLine filled -> valid
    const inputs = wrapper.findAll('input')
    const vm = wrapper.vm as any
    vm.prodLine = 'Line 1 - Battery Assembly'
    await wrapper.vm.$nextTick()
    expect(vm.isCostCenterValid).toBe(true)
    expect(wrapper.text()).toContain('Cost Center Tagged')

    // 2. Only project filled -> valid
    vm.prodLine = ''
    vm.project = 'PRJ-TESLA-MOD3'
    await wrapper.vm.$nextTick()
    expect(vm.isCostCenterValid).toBe(true)

    // 3. Only department filled -> valid
    vm.project = ''
    vm.department = 'Automation & Robotics'
    await wrapper.vm.$nextTick()
    expect(vm.isCostCenterValid).toBe(true)

    // 4. All empty -> invalid
    vm.department = ''
    await wrapper.vm.$nextTick()
    expect(vm.isCostCenterValid).toBe(false)
  })
})

describe('AssetTemplatesManager Component', () => {
  const sampleTemplates: AssetTemplateDefinition[] = [
    {
      id: 'tmpl-ipc-1',
      name: 'Siemens IPC Blueprint',
      topLevelCategory: 'Hardware',
      identifierPattern: 'IPC-{number}',
      sequentialCounter: 101,
      description: 'Industrial PC for harsh line environments',
      tags: ['ipc', 'siemens', 'tier1'],
      fixedFields: {
        manufacturer: 'Siemens',
        supplier: 'Siemens Industry AG',
        category: 'Hardware',
        basePriceEur: 1200,
        specs: { cpu: 'Intel i7', ram: '32GB' },
        defaultOwner: { type: 'organization', id: 'org-1', name: 'Heimdall Org' }
      },
      instanceSpecificFieldsSchema: [
        { key: 'serialNumber', label: 'Serial Number', type: 'string', required: true }
      ],
      createdAt: '2026-02-01T00:00:00Z',
      updatedAt: '2026-02-01T00:00:00Z'
    }
  ]

  it('defaults to collapsed tree view and renders template tags', () => {
    const wrapper = mount(AssetTemplatesManager, {
      props: {
        templates: sampleTemplates
      },
      global: {
        stubs: {
          Button: { template: '<button><slot /></button>' },
          CreateEditTemplateModal: true
        }
      }
    })

    // Renders template header and tags
    expect(wrapper.text()).toContain('Siemens IPC Blueprint')
    expect(wrapper.text()).toContain('#ipc')
    expect(wrapper.text()).toContain('#siemens')

    // Collapsed by default: Fixed Template Specs is not rendered yet
    expect(wrapper.text()).not.toContain('Fixed Template Specs:')
  })
})

// Supplier and template CRUD moved to the backend catalogue: PartsCatalogueBackend.test.ts.
describe('Relational Tags Store Integration', () => {
  it('manages relational known tags and item tag associations', () => {
    const tags = partsInventoryStore.getKnownTags()
    expect(tags.length).toBeGreaterThanOrEqual(1)
    expect(tags.some(t => t.key === 'category' && t.value === 'IPC')).toBe(true)

    const assigned = partsInventoryStore.assignTagToItem('prt-ipc-test', 'env', 'harsh')
    expect(assigned.tagKey).toBe('env')
    expect(assigned.tagValue).toBe('harsh')

    const itemTags = partsInventoryStore.getItemTags('prt-ipc-test')
    expect(itemTags.length).toBe(1)
    expect(itemTags[0].tagValue).toBe('harsh')
  })
})

describe('CreateEditTemplateModal Component', () => {
  it('mounts properly and provides template creation form with schema builder', () => {
    const wrapper = mount(CreateEditTemplateModal, {
      props: {
        open: true,
        mode: 'create',
        availableTemplates: []
      },
      global: {
        stubs: {
          Dialog: { template: '<div><slot /></div>' },
          DialogContent: { template: '<div><slot /></div>' },
          DialogHeader: { template: '<div><slot /></div>' },
          DialogTitle: { template: '<h2><slot /></h2>' },
          DialogDescription: { template: '<p><slot /></p>' },
          DialogFooter: { template: '<div><slot /></div>' },
          Button: { template: '<button><slot /></button>' },
          Input: {
            props: ['modelValue'],
            emits: ['update:modelValue'],
            template: '<input :value="modelValue" @input="$emit(\'update:modelValue\', $event.target.value)" />'
          },
          Label: { template: '<label><slot /></label>' }
        }
      }
    })

    expect(wrapper.text()).toContain('Create Asset Template')
    expect(wrapper.text()).toContain('1. Identity & Scheme')
    expect(wrapper.text()).toContain('2. OEM & Fixed Specs')
    expect(wrapper.text()).toContain('3. Instance Schema')
  })
})
