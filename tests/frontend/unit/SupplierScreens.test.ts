import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { defineComponent, h } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'
import { emptySupplierForm, filterSuppliers, mayEditSupplier, supplierBody, supplierToForm, type SupplierRow } from '~/utils/suppliers'
import { navMenu } from '~/constants/menus'
import { isRegisteredSkeletonRoute } from '~/utils/pageSkeleton'

/**
 * Suppliers screen (TODO "No supplier list screen"): /dashboard/inventory/suppliers lists the parts catalogue's
 * suppliers (own and shared), /dashboard/inventory/suppliers/<id> shows one; create / edit / delete against the backend (`/api/v1/parts-catalogue/suppliers`)
 * routes with ComponentManagement, shared suppliers read-only for tenants.
 */
vi.mock('~/components/ui/dialog', () => {
  const pass = (name: string, tag = 'div') => defineComponent({ name, inheritAttrs: false, setup: (_p, { slots, attrs }) => () => h(tag, attrs, slots.default?.()) })
  return {
    Dialog: defineComponent({ name: 'Dialog', props: ['open'], emits: ['update:open'], setup: (p, { slots }) => () => (p.open ? h('div', { 'data-dialog': '' }, slots.default?.()) : null) }),
    DialogContent: pass('DialogContent'), DialogScrollContent: pass('DialogScrollContent'), DialogHeader: pass('DialogHeader'), DialogFooter: pass('DialogFooter'),
    DialogTitle: pass('DialogTitle', 'h2'), DialogDescription: pass('DialogDescription', 'p')
  }
})

import SupplierFormDialog from '~/components/inventory/SupplierFormDialog.vue'

const rows: SupplierRow[] = [
  { id: 'supp-festo', name: 'Festo', contactPerson: 'Anna Berg', email: 'orders@festo.example', leadTimeDays: 5, organizationId: 'org-a' },
  { id: 'supp-shared', name: 'Siemens Spares', notes: 'Framework contract', organizationId: null }
]

describe('supplier helpers', () => {
  it('searches every text field', () => {
    expect(filterSuppliers(rows, 'ANNA').map(s => s.id)).toEqual(['supp-festo'])
    expect(filterSuppliers(rows, 'framework').map(s => s.id)).toEqual(['supp-shared'])
    expect(filterSuppliers(rows, ' ')).toHaveLength(2)
  })

  it('lets ComponentManagement edit own suppliers, shared ones only for platform-wide roles', () => {
    expect(mayEditSupplier(rows[0]!, { canManageComponents: true, canAccessEveryOrganization: false })).toBe(true)
    expect(mayEditSupplier(rows[1]!, { canManageComponents: true, canAccessEveryOrganization: false })).toBe(false)
    expect(mayEditSupplier(rows[1]!, { canManageComponents: true, canAccessEveryOrganization: true })).toBe(true)
    expect(mayEditSupplier(rows[0]!, { canManageComponents: false, canAccessEveryOrganization: true })).toBe(false)
  })

  it('builds a full replacement body: emptied fields become null, checks as the backend does', () => {
    const form = { ...supplierToForm(rows[0]!), contactPerson: '  ', leadTimeDays: '7' }
    expect(supplierBody(form)).toEqual({ body: { name: 'Festo', contactPerson: null, email: 'orders@festo.example', phoneNumber: null, website: null, leadTimeDays: 7, address: null, notes: null } })
    expect(supplierBody(emptySupplierForm())).toEqual({ problems: ['A name is required.'] })
    expect(supplierBody({ ...emptySupplierForm(), name: 'X', leadTimeDays: '3651' })).toHaveProperty('problems')
    expect(supplierBody({ ...emptySupplierForm(), name: 'X', leadTimeDays: '1.5' })).toHaveProperty('problems')
    expect(supplierBody({ ...emptySupplierForm(), name: 'X', email: 'no-at-sign' })).toHaveProperty('problems')
    expect(supplierBody({ ...emptySupplierForm(), name: 'x'.repeat(256) })).toHaveProperty('problems')
  })
})

describe('SupplierFormDialog', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  beforeEach(() => {
    fetchMock = vi.fn(async (_url: string, options: any) => ({ id: 'supp-new', ...options.body }))
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => vi.unstubAllGlobals())

  it('creates a supplier and refuses an empty name before calling the server', async () => {
    const wrapper = mount(SupplierFormDialog, { props: { open: true } })
    await wrapper.get('[data-testid="supplier-form"]').trigger('submit')
    expect(wrapper.get('[data-testid="supplier-problems"]').text()).toContain('A name is required.')
    expect(fetchMock).not.toHaveBeenCalled()
    await wrapper.get('input[data-testid="supplier-name"]').setValue('Bosch Rexroth')
    await wrapper.get('input[data-testid="supplier-leadTimeDays"]').setValue('10')
    await wrapper.get('[data-testid="supplier-form"]').trigger('submit')
    await flushPromises()
    const [url, options] = fetchMock.mock.calls[0]!
    expect(url).toBe('/api/v1/parts-catalogue/suppliers')
    expect(options.method).toBe('POST')
    expect(options.body).toMatchObject({ name: 'Bosch Rexroth', leadTimeDays: 10 })
    expect(wrapper.emitted('saved')).toHaveLength(1)
  })

  it('edits with PUT and shows the backend refusal', async () => {
    fetchMock.mockRejectedValueOnce(Object.assign(new Error('Forbidden'), { statusCode: 403, data: { message: 'Shared catalogue entries can only be changed by platform administrators.' } }))
    const wrapper = mount(SupplierFormDialog, { props: { open: true, supplier: rows[1] } })
    expect((wrapper.get('input[data-testid="supplier-name"]').element as HTMLInputElement).value).toBe('Siemens Spares')
    await wrapper.get('[data-testid="supplier-form"]').trigger('submit')
    await flushPromises()
    expect(fetchMock.mock.calls[0]![0]).toBe('/api/v1/parts-catalogue/suppliers/supp-shared')
    expect(fetchMock.mock.calls[0]![1].method).toBe('PUT')
    expect(wrapper.get('[data-testid="supplier-problems"]').text()).toContain('platform administrators')
    expect(wrapper.emitted('saved')).toBeUndefined()
  })
})

describe('supplier screens are reachable', () => {
  it('has a sidebar entry under Assets, gated by the inventory module, and skeleton routes', () => {
    const assets = navMenu.find(g => g.id === 'assets')!.items
    expect(assets.find(i => i.link === '/dashboard/inventory/suppliers')).toMatchObject({ title: 'Suppliers', requiredModule: 'inventory' })
    expect(isRegisteredSkeletonRoute('/dashboard/inventory/suppliers')).toBe(true)
    expect(isRegisteredSkeletonRoute('/dashboard/inventory/suppliers/x-1')).toBe(true)
  })
})
