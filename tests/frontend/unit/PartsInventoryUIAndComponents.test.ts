import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import UsePartModal from '../../../src/frontend/web/app/components/inventory/UsePartModal.vue'
import AssetTemplatesManager from '../../../src/frontend/web/app/components/inventory/AssetTemplatesManager.vue'
import MachineDocumentImportModal from '../../../src/frontend/web/app/components/inventory/MachineDocumentImportModal.vue'
import SparePartsPolicyManager from '../../../src/frontend/web/app/components/inventory/SparePartsPolicyManager.vue'
import type { InventoryPart, AssetTemplateDefinition, MachineSparePartItem, SparePartsReportingSummary } from '../../../src/frontend/web/app/types/inventory'
import { pickSearchable } from './helpers/choiceControls'

const mockPart: InventoryPart = {
  id: 'prt-test-1',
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
  stockAlertStatus: 'optimal',
  createdAt: '2026-02-01T00:00:00Z',
  updatedAt: '2026-02-01T00:00:00Z'
}

const mockBulkPart: InventoryPart = {
  id: 'prt-bulk-1',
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
  quantity: 10,
  minQuantity: 5,
  stockAlertStatus: 'optimal',
  createdAt: '2026-02-01T00:00:00Z',
  updatedAt: '2026-02-01T00:00:00Z'
}

const mockBaseTemplate: AssetTemplateDefinition = {
  id: 'tmpl-base-hardware',
  name: 'Base Industrial Hardware',
  topLevelCategory: 'Hardware',
  identifierPattern: 'HW-{number}',
  sequentialCounter: 100,
  description: 'Generic root hardware template',
  fixedFields: {
    manufacturer: 'Generic OEM',
    category: 'Hardware',
    basePriceEur: 1500,
    specs: {},
    defaultOwner: { type: 'organization', id: 'org-root', name: 'Heimdall Manufacturing Org' }
  },
  instanceSpecificFieldsSchema: [],
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z'
}

const mockTemplate: AssetTemplateDefinition = {
  id: 'tmpl-ipc-controller',
  name: 'Industrial PC Controller',
  topLevelCategory: 'Hardware',
  extendsTemplateId: 'tmpl-base-hardware',
  identifierPattern: 'IPC-{number}',
  sequentialCounter: 104,
  description: 'High-reliability IPC cabinet controller node',
  fixedFields: {
    manufacturer: 'Beckhoff Automation',
    category: 'Controller',
    basePriceEur: 2850,
    specs: { ramGB: 16 },
    defaultOwner: { type: 'organization', id: 'org-root', name: 'Heimdall Manufacturing Org' }
  },
  instanceSpecificFieldsSchema: [
    { key: 'serialNumber', label: 'Serial Number', type: 'string' }
  ],
  instances: [mockPart],
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z'
}

const mockSparePart: MachineSparePartItem = {
  id: 'sp-1',
  machineId: 'mach-1',
  machineName: 'Line 1 - OP10 CNC Cell',
  partId: 'prt-test-1',
  partName: 'Beckhoff CX5140 Modular Controller IPC',
  customIdentifier: 'IPC-1001',
  unitsPerMachine: 1,
  fractionalRatio: 1 / 3,
  upperBoundQuantity: 2,
  upperBoundCostEur: 8000,
  activeMachinesInProduction: 6,
  requiredSparesCalculated: 2,
  onHandSpares: 1,
  alternativeSparesAvailable: 1,
  coverageStatus: 'covered',
  unitPriceEur: 2850,
  totalHoldingValuationEur: 2850
}

const mockReporting: SparePartsReportingSummary = {
  totalDefinedSpareParts: 1,
  totalCovered: 1,
  totalShortages: 0,
  criticalShortages: 0,
  totalHoldingValuationEur: 2850,
  currencyConversions: {
    HUF: 1140000,
    USD: 3078,
    GBP: 2422.5
  }
}

describe('Parts Inventory UI & Component Integration Tests', () => {
  // -------------------------------------------------------------------------
  // UsePartModal Tests
  // -------------------------------------------------------------------------
  describe('UsePartModal.vue', () => {
    // The sheet is a real dialog (r9 A5): its content is rendered into the document body.
    it('renders with part summary and mandatory cost center indicators', async () => {
      const wrapper = mount(UsePartModal, {
        props: {
          open: true,
          part: mockPart
        },
        attachTo: document.body
      })
      await flushPromises()

      const text = document.body.textContent || ''
      expect(text).toContain('Use Part / Consume from Stock')
      expect(text).toContain('IPC-1001')
      expect(text).toContain('Production Line')
      expect(text).toContain('Project Identifier')
      expect(text).toContain('Department')
      wrapper.unmount()
    })

    it('requires at least one mandatory cost center field before allowing submission', async () => {
      const wrapper = mount(UsePartModal, {
        props: {
          open: true,
          part: mockPart
        },
        attachTo: document.body
      })
      await flushPromises()

      // Try submitting without any cost center fields
      const submitBtn = () => [...document.body.querySelectorAll('button')].find(b => b.textContent?.includes('Confirm Use Part'))
      expect(submitBtn()?.hasAttribute('disabled')).toBe(true)

      // Providing at least one cost center (e.g. project) enables submission (OR relation)
      const projectInput = document.body.querySelector<HTMLInputElement>('input[placeholder*="PRJ-2026"]')!
      projectInput.value = 'PRJ-2026-TEST'
      projectInput.dispatchEvent(new Event('input'))
      await flushPromises()
      expect(submitBtn()?.hasAttribute('disabled')).toBe(false)
      wrapper.unmount()
    })
  })

  // -------------------------------------------------------------------------
  // AssetTemplatesManager Tests
  // -------------------------------------------------------------------------
  describe('AssetTemplatesManager.vue', () => {
    it('renders template inheritance, fixed specs, and instance tree view upon expansion', async () => {
      const wrapper = mount(AssetTemplatesManager, {
        props: {
          templates: [mockBaseTemplate, mockTemplate]
        }
      })

      expect(wrapper.text()).toContain('Industrial PC Controller')
      expect(wrapper.text()).toContain('Hardware')
      expect(wrapper.text()).toContain('Inherits: Base Industrial Hardware')
      expect(wrapper.text()).toContain('IPC-{number}')
      // Collapsed by default
      expect(wrapper.text()).not.toContain('IPC-1001')

      // Click template header to expand instances tree
      const headers = wrapper.findAll('.cursor-pointer')
      const ipcHeader = headers.find(h => h.text().includes('Industrial PC Controller'))
      await ipcHeader?.trigger('click')

      expect(wrapper.text()).toContain('IPC-1001')
    })
  })

  // -------------------------------------------------------------------------
  // MachineDocumentImportModal Tests
  // -------------------------------------------------------------------------
  describe('MachineDocumentImportModal.vue', () => {
    it('parses ChatGPT BOM output with split modular controller IPC assets preview', () => {
      vi.stubGlobal('$fetch', vi.fn(async () => ({ success: true, machines: [] })))
      const wrapper = mount(MachineDocumentImportModal, {
        props: { open: true }
      })

      expect(wrapper.text()).toContain('Machine Document Import (AI / ChatGPT)')
      expect(wrapper.text()).toContain('ChatGPT JSON & BOM')
      expect(wrapper.text()).toContain('Parsed Asset Tree Preview')
      expect(wrapper.text()).toContain('Split Modular Child Components')
      vi.unstubAllGlobals()
    })
  })

  // -------------------------------------------------------------------------
  // SparePartsPolicyManager Tests
  // -------------------------------------------------------------------------
  describe('SparePartsPolicyManager.vue', () => {
    it('renders coverage rate, fractional ratios, and upper bound caps', () => {
      const wrapper = mount(SparePartsPolicyManager, {
        props: {
          spareParts: [mockSparePart],
          reporting: mockReporting
        }
      })

      expect(wrapper.text()).toContain('Machine Spare Parts & Policy Requirements')
      expect(wrapper.text()).toContain('Coverage Rate')
      expect(wrapper.text()).toContain('100%')
      expect(wrapper.text()).toContain('Line 1 - OP10 CNC Cell')
      expect(wrapper.text()).toContain('Max 2 qty')
    })
  })
})
