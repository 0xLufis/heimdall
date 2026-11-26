import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import { toInventoryPart } from '~~/server/utils/inventoryBackend'
import { partStateBadge, partClassLabel } from '~/utils/stockLevel'
import type { InventoryPart } from '~/types/inventory'

/**
 * Inventory flows of the r9 flow review: no invented intake values (B1), class and price as entered (B2), "Use part"
 * with the plant's lines and the chosen station kept (B3), adjust stock and install on a station as visible actions,
 * the scrapped state on the part page, and sheets that close with Escape (A5).
 */
const apiV1 = vi.hoisted(() => vi.fn())
vi.mock('~/utils/apiV1', () => ({ apiV1 }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))
const parts = vi.hoisted(() => ({
  usePart: vi.fn(async () => ({})),
  serializeOnUse: vi.fn(async () => ({})),
  transitionLifecycle: vi.fn(async () => ({})),
  fetchIndexedFields: vi.fn(async () => {}),
  fetchAuditLogs: vi.fn(async () => {})
}))
vi.mock('~/composables/usePartsInventory', () => ({
  usePartsInventory: () => ({
    ...parts,
    auditLogs: ref([]),
    indexedFields: ref({ manufacturers: [], suppliers: [], categories: [], locations: [], costCenters: [], machines: [{ id: 'de30de30-0000-4000-8000-000000000030', name: 'NV-L1-OP030' }] }),
    formatCurrency: (v: number) => new Intl.NumberFormat('de-DE', { minimumFractionDigits: Math.round(v * 100) % 100 ? 2 : 0, maximumFractionDigits: 2 }).format(v),
    editPart: vi.fn()
  })
}))
vi.mock('~/composables/useInventoryLive', () => ({ useInventoryLive: () => ({ onInventoryUpdate: () => {} }) }))
vi.mock('~/composables/useRbacPermission', () => ({ useRbacPermission: () => ({ canExecuteRemote: ref(false) }), RBAC_TOOLTIPS: { REMOTE_EXECUTION: '' } }))
vi.mock('vue-router', () => ({ useRoute: () => ({ params: { id: 'a1b2c3d4-0000-4000-8000-000000000001' }, path: '/dashboard/inventory/x', query: {} }), useRouter: () => ({ push: vi.fn() }) }))

const part = (over: Partial<InventoryPart> = {}): InventoryPart => ({
  id: 'a1b2c3d4-0000-4000-8000-000000000001', organizationId: 'org-a', customIdentifier: 'UIREV2-NOZ-08', name: 'Dispense nozzle 0.8 mm', category: 'Hardware', subCategory: 'Spare Part',
  trackingType: 'bulk', condition: 'new', operationalState: 'working', manufacturer: { name: 'Unknown' }, location: 'Crib Z', priceEur: 12.5, quantity: 5, minQuantity: 1,
  tags: [], createdAt: '', updatedAt: '', ...over
} as InventoryPart)

describe('inventory values as entered (B2)', () => {
  it('reads 12.50 EUR back to the cent from the backend\'s HUF', () => {
    expect(toInventoryPart({ id: 'p', costInHUF: 5000 } as any).priceEur).toBe(12.5)
    expect(toInventoryPart({ id: 'p', costInHUF: 8000 } as any).priceEur).toBe(20)
  })

  it('labels the class with the sub-class the part was registered with, and the condition', () => {
    expect(partClassLabel({ category: 'Hardware', subCategory: 'Spare Part' })).toBe('Spare Part (Hardware)')
    expect(partClassLabel({ category: 'Hardware', subCategory: 'HardwareComponent' })).toBe('Hardware')
    expect(partStateBadge({ condition: 'scrap', operationalState: 'broken' })).toEqual({ label: 'Scrapped', tone: 'bad' })
    expect(partStateBadge({ condition: 'new', operationalState: 'working' })).toEqual({ label: 'New', tone: 'ok' })
    expect(partStateBadge({})).toBeNull()
  })
})

describe('part page (B2, B3, addendum)', () => {
  let current: InventoryPart
  let Page: any
  beforeEach(async () => {
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
      if (String(url).startsWith('/api/inventory/parts/')) return { part: current }
      if (url === '/api/machine-groups') return [{ name: 'Line 1' }, { name: 'Resin dispensing' }]
      return {}
    }))
    Page ??= (await import('~/pages/dashboard/inventory/[id].vue')).default
  }, 60_000)

  const mountPage = async () => {
    const wrapper = mount(Page, { attachTo: document.body, global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, RemoteQuickViewModal: true, RbacTooltip: { template: '<div><slot /></div>' } } } })
    await flushPromises()
    return wrapper
  }

  it('shows what the part records and nothing invented; adjust stock for bulk stock', async () => {
    current = part()
    const wrapper = await mountPage()
    const text = wrapper.text()
    expect(wrapper.find('[data-testid="part-class"]').text()).toBe('Spare Part (Hardware)')
    expect(text).toContain('€12,50')
    expect(wrapper.find('[data-testid="part-manufacturer"]').text()).toBe('Not set')
    for (const invented of ['Verified', 'C-100 Operations', 'OEM Standard', 'Warehouse Central', 'Automation']) expect(text).not.toContain(invented)
    expect(wrapper.find('[data-testid="part-adjust-stock"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="part-install"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('marks a scrapped part and offers no install for it', async () => {
    current = part({ trackingType: 'serialized', condition: 'scrap', operationalState: 'broken', quantity: 1 })
    const wrapper = await mountPage()
    expect(wrapper.find('[data-testid="part-state"]').text()).toBe('Scrapped')
    expect(wrapper.find('[data-testid="part-install"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('a shared part (no organisation) is read-only: notice, no use, edit, adjust or install', async () => {
    current = part({ organizationId: null, trackingType: 'serialized', quantity: 1 })
    const wrapper = await mountPage()
    expect(wrapper.find('[data-testid="read-only-notice"]').text()).toContain('Shared part (no organisation)')
    for (const id of ['part-use', 'part-edit', 'part-adjust-stock', 'part-install']) expect(wrapper.find(`[data-testid="${id}"]`).exists()).toBe(false)
    wrapper.unmount()
    // The mapper keeps the organisation the backend stored (null = shared).
    expect(toInventoryPart({ id: 'p', organizationId: null } as any).organizationId).toBeNull()
    expect(toInventoryPart({ id: 'p', organizationId: 'org-a' } as any).organizationId).toBe('org-a')
  })

  it('installs a serialized part on a chosen station through the lifecycle transition', async () => {
    current = part({ trackingType: 'serialized', quantity: 1 })
    const wrapper = await mountPage()
    await wrapper.find('[data-testid="part-install"]').trigger('click')
    await flushPromises()
    const dialog = wrapper.findComponent({ name: 'InstallOnStationDialog' })
    expect(dialog.props('open')).toBe(true)
    ;(dialog.vm as any).$.setupState.machineId = 'de30de30-0000-4000-8000-000000000030'
    await flushPromises()
    document.querySelector<HTMLFormElement>('[data-testid="install-dialog"] form')!.dispatchEvent(new Event('submit'))
    await flushPromises()
    expect(parts.transitionLifecycle).toHaveBeenCalledWith(current.id, 'in_machine', expect.objectContaining({ machineId: 'de30de30-0000-4000-8000-000000000030' }))
    wrapper.unmount()
  })
})

describe('adjust stock dialog', () => {
  it('adds units through the restock endpoint with the reason, and refuses without one', async () => {
    const { default: AdjustStockDialog } = await import('~/components/inventory/AdjustStockDialog.vue')
    apiV1.mockResolvedValue({})
    const wrapper = mount(AdjustStockDialog, { props: { open: true, part: part() }, attachTo: document.body })
    await flushPromises()
    const state = (wrapper.vm as any).$.setupState
    state.quantity = 3
    await flushPromises()
    document.querySelector<HTMLFormElement>('[data-testid="adjust-stock-dialog"] form')!.dispatchEvent(new Event('submit'))
    await flushPromises()
    expect(document.querySelector('[data-testid="adjust-error"]')?.textContent).toContain('reason')
    expect(apiV1).not.toHaveBeenCalled()
    state.reason = 'Delivery PO 4711'
    await flushPromises()
    document.querySelector<HTMLFormElement>('[data-testid="adjust-stock-dialog"] form')!.dispatchEvent(new Event('submit'))
    await flushPromises()
    expect(apiV1).toHaveBeenCalledWith(`inventory/${part().id}/restock`, { method: 'POST', body: { quantity: 3, notes: 'Delivery PO 4711' } })
    expect(wrapper.emitted('adjusted')).toHaveLength(1)
    wrapper.unmount()
  })
})

describe('use part (B3) and sheets (A5)', () => {
  beforeEach(() => {
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => (url === '/api/machine-groups' ? [{ name: 'Resin dispensing' }, { name: 'Line 1' }] : {})))
  })

  it('offers the plant\'s machine groups as lines, names stations without their uuid, keeps the station and does not close itself', async () => {
    const { default: UsePartModal } = await import('~/components/inventory/UsePartModal.vue')
    const wrapper = mount(UsePartModal, { props: { open: true, part: part() }, attachTo: document.body })
    await flushPromises()
    const html = document.body.innerHTML
    expect(html).not.toContain('Line 2 - Battery Module Assembly')
    const setup = (wrapper.vm as any).$.setupState
    expect(setup.productionLines).toEqual(['Line 1', 'Resin dispensing'])
    setup.selectedMachineId = 'de30de30-0000-4000-8000-000000000030'
    setup.form.prodLine = 'Line 1'
    await setup.handleSubmit()
    const used = wrapper.emitted('used')![0]![0] as any
    expect(used.machineId).toBe('de30de30-0000-4000-8000-000000000030')
    expect(used.machineName).toBe('NV-L1-OP030')
    await new Promise(r => setTimeout(r, 700))
    expect(wrapper.emitted('update:open')).toBeFalsy()
    wrapper.unmount()
  })

  it('closes the audit history sheet with Escape', async () => {
    const { default: PartAuditLogDrawer } = await import('~/components/inventory/PartAuditLogDrawer.vue')
    const wrapper = mount(PartAuditLogDrawer, { props: { open: true, part: part(), auditLogs: [] }, attachTo: document.body })
    await flushPromises()
    const sheet = document.querySelector('[data-testid="PartAuditLogDrawer-sheet"]')!
    expect(sheet.getAttribute('role')).toBe('dialog')
    sheet.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flushPromises()
    expect(wrapper.emitted('update:open')?.at(-1)).toEqual([false])
    wrapper.unmount()
  })
})
