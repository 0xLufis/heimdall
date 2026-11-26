import { describe, it, expect, vi, beforeEach } from 'vitest'
import { defineComponent, h } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'

/**
 * Trust-store CAs bound to an organisation (backend `trusted_ca_certificates.organization_id`, Y1 dece80e9):
 * the BFF passes `organizationId` on import and binds / unbinds a stored CA through `PUT trust-store/{id}/organization`
 * (SystemAdministration on both sides), and the trust store shows and changes the binding
 * (follow-up trust-store-org-ui).
 */
const backendFetch = vi.hoisted(() => vi.fn())
const requirePolicy = vi.hoisted(() => vi.fn(async () => ({ id: 'u', role: 'system_admin' })))
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/authz', () => ({ requirePolicy }))

const canAdministerSystem = vi.hoisted(() => ({ value: true }))
vi.mock('~/composables/useRbacPermission', () => ({
  useRbacPermission: () => ({
    userRole: { value: 'system_admin' },
    checkCapability: (c: string) => (c === 'canAdministerSystem' ? canAdministerSystem.value : true),
    getCapabilityTooltip: () => 'Requires system administration.'
  })
}))
vi.mock('~/components/ui/dialog', () => {
  const pass = (name: string, tag = 'div') => defineComponent({ name, inheritAttrs: false, setup: (_p, { slots, attrs }) => () => h(tag, attrs, slots.default?.()) })
  return {
    Dialog: defineComponent({ name: 'Dialog', props: ['open'], emits: ['update:open'], setup: (p, { slots }) => () => (p.open ? h('div', { 'data-dialog': '' }, slots.default?.()) : null) }),
    DialogContent: pass('DialogContent'), DialogHeader: pass('DialogHeader'), DialogFooter: pass('DialogFooter'),
    DialogTitle: pass('DialogTitle', 'h2'), DialogDescription: pass('DialogDescription', 'p')
  }
})
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast }))

import trustImportHandler from '../../../src/frontend/web/server/api/pki/trust-store.post'
import TrustStoreTable from '~/components/pki/TrustStoreTable.vue'
import { canBindTrustOrganization, normalizeTrustedCa, PLATFORM_TRUST_LABEL, trustOrganizationInput, trustOrganizationLabel } from '~/utils/pki'

const ID = 'c1b15015-cff1-5825-8ed4-6dfe1627ab63'
const PEM = '-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----'

function ev(body?: unknown, id?: string, method = 'POST') {
  return {
    method,
    context: { params: id ? { id } : {} },
    headers: new Headers(),
    node: { req: { method, url: '/api/pki/x', headers: {} }, res: { setHeader: vi.fn(), getHeader: vi.fn() } },
    path: '/api/pki/x',
    _requestBody: body === undefined ? undefined : JSON.stringify(body)
  } as any
}

beforeEach(() => {
  backendFetch.mockReset()
  requirePolicy.mockReset()
  requirePolicy.mockImplementation(async () => ({ id: 'u', role: 'system_admin' }))
  canAdministerSystem.value = true
  toast.success.mockClear()
  toast.error.mockClear()
})

describe('trust-store organisation helpers', () => {
  it('reads the binding of either casing; none is a platform CA', () => {
    expect(normalizeTrustedCa({ id: '1', organizationId: 'org-a' }).organizationId).toBe('org-a')
    expect(normalizeTrustedCa({ Id: '1', OrganizationId: 'org-b' }).organizationId).toBe('org-b')
    expect(normalizeTrustedCa({ id: '1', organizationId: null }).organizationId).toBeNull()
    expect(normalizeTrustedCa({ id: '1' }).organizationId).toBeNull()
  })

  it('labels the binding by name, the id when unlisted, and "Platform (all organisations)" when none', () => {
    expect(trustOrganizationLabel('org-a', { 'org-a': 'Plant A' })).toBe('Plant A')
    expect(trustOrganizationLabel('org-x', { 'org-a': 'Plant A' })).toBe('org-x')
    expect(trustOrganizationLabel(null)).toBe(PLATFORM_TRUST_LABEL)
    expect(PLATFORM_TRUST_LABEL).toBe('Platform (all organisations)')
  })

  it('only external CAs can be bound (the backend refuses Heimdall CAs)', () => {
    expect(canBindTrustOrganization({ source: 'ad', status: 'Active' })).toBe(true)
    expect(canBindTrustOrganization({ source: 'imported', status: 'Disabled' })).toBe(true)
    expect(canBindTrustOrganization({ source: 'heimdall-self-signed', status: 'Active' })).toBe(false)
    expect(canBindTrustOrganization({ source: 'heimdall-subordinate', status: 'Superseded' })).toBe(false)
  })

  it('accepts an id or nothing (platform), refuses anything else', () => {
    expect(trustOrganizationInput(undefined)).toEqual({ organizationId: null, problem: null })
    expect(trustOrganizationInput('  ')).toEqual({ organizationId: null, problem: null })
    expect(trustOrganizationInput(' org-a ')).toEqual({ organizationId: 'org-a', problem: null })
    expect(trustOrganizationInput(42).problem).toMatch(/string/)
    expect(trustOrganizationInput('x'.repeat(256)).problem).toMatch(/255/)
  })
})

describe('trust-store organisation BFF routes', () => {
  it('import passes the chosen organisation, or null for a platform CA', async () => {
    backendFetch.mockResolvedValue([{ id: ID, subject: 'CN=Root', source: 'ad', status: 'Active', organizationId: 'org-a' }])
    const rows: any = await trustImportHandler(ev({ pem: PEM, source: 'ad', organizationId: ' org-a ' }))
    expect(rows[0].organizationId).toBe('org-a')
    expect(backendFetch).toHaveBeenLastCalledWith(expect.anything(), 'certificatemanagement/trust-store/import',
      { method: 'POST', body: { pem: PEM, source: 'ad', notes: null, organizationId: 'org-a' } })
    await trustImportHandler(ev({ pem: PEM, source: 'ad' }))
    expect(backendFetch.mock.calls.at(-1)![2].body.organizationId).toBeNull()
    await expect(trustImportHandler(ev({ pem: PEM, source: 'ad', organizationId: 7 }))).rejects.toMatchObject({ statusCode: 400 })
    expect(backendFetch).toHaveBeenCalledTimes(2)
  })

})

describe('the trust store table', () => {
  const rows = [
    normalizeTrustedCa({ id: 'ad-1', subject: 'CN=AD Root', source: 'ad', status: 'Active', organizationId: 'org-a' }),
    normalizeTrustedCa({ id: 'imp-1', subject: 'CN=Vendor CA', source: 'imported', status: 'Active', organizationId: null }),
    normalizeTrustedCa({ id: 'hd-1', subject: 'CN=Heimdall Root', source: 'heimdall-self-signed', status: 'Active' })
  ]
  const organizations = { 'org-a': 'Plant A', 'org-b': 'Plant B' }
  const mountTable = (extra: Record<string, unknown> = {}) => mount(TrustStoreTable, {
    props: { rows, organizations, importTrustedCa: vi.fn(async () => 1), setTrust: vi.fn(), setTrustOrganization: vi.fn(async () => {}), ...extra }
  })

  it('shows each CA\'s organisation', () => {
    const cells = mountTable().findAll('[data-testid="pki-trust-organization"]').map(c => c.text())
    expect(cells).toEqual(['Plant A', 'Platform (all organisations)', 'Platform (all organisations)'])
  })

  it('offers the binding for external CAs to system administrators only', () => {
    expect(mountTable().findAll('[data-testid="pki-trust-bind"]')).toHaveLength(2)
    canAdministerSystem.value = false
    expect(mountTable().findAll('[data-testid="pki-trust-bind"]')).toHaveLength(0)
  })

  it('rebinds a CA, or makes it a platform CA again, through the dialog', async () => {
    const setTrustOrganization = vi.fn(async () => {})
    const wrapper = mountTable({ setTrustOrganization })
    await wrapper.findAll('[data-testid="pki-trust-bind"]')[0]!.trigger('click')
    const select = wrapper.get('[data-testid="pki-trust-bind-target"]')
    expect((select.element as HTMLSelectElement).value).toBe('org-a')
    expect(wrapper.get('[data-testid="pki-trust-bind-submit"]').attributes('disabled')).toBeDefined()
    await select.setValue('org-b')
    await wrapper.get('[data-testid="pki-trust-bind-submit"]').trigger('click')
    await flushPromises()
    expect(setTrustOrganization).toHaveBeenCalledWith('ad-1', 'org-b')
    expect(wrapper.find('[data-testid="pki-trust-bind-dialog"]').exists()).toBe(false)

    await wrapper.findAll('[data-testid="pki-trust-bind"]')[0]!.trigger('click')
    await wrapper.get('[data-testid="pki-trust-bind-target"]').setValue('')
    await wrapper.get('[data-testid="pki-trust-bind-submit"]').trigger('click')
    await flushPromises()
    expect(setTrustOrganization).toHaveBeenLastCalledWith('ad-1', null)
  })

  it('keeps the dialog open with the backend\'s reason when the change is refused', async () => {
    const setTrustOrganization = vi.fn(async () => { throw Object.assign(new Error('x'), { statusCode: 400, data: { statusMessage: "Organization 'org-b' does not exist." } }) })
    const wrapper = mountTable({ setTrustOrganization })
    await wrapper.findAll('[data-testid="pki-trust-bind"]')[1]!.trigger('click')
    await wrapper.get('[data-testid="pki-trust-bind-target"]').setValue('org-b')
    await wrapper.get('[data-testid="pki-trust-bind-submit"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="pki-trust-bind-error"]').text()).toBe("Organization 'org-b' does not exist.")
    expect(wrapper.find('[data-testid="pki-trust-bind-dialog"]').exists()).toBe(true)
  })

  it('imports for the chosen organisation; the default is a platform CA', async () => {
    const importTrustedCa = vi.fn(async () => 1)
    const wrapper = mountTable({ importTrustedCa })
    await wrapper.get('[data-testid="pki-trust-import-toggle"]').trigger('click')
    await wrapper.get('[data-testid="pki-trust-import"] textarea').setValue(PEM)
    await wrapper.get('[data-testid="pki-trust-import-submit"]').trigger('click')
    await flushPromises()
    expect(importTrustedCa).toHaveBeenLastCalledWith(PEM, 'ad', '', null)

    await wrapper.get('[data-testid="pki-trust-import-toggle"]').trigger('click')
    await wrapper.get('[data-testid="pki-trust-import"] textarea').setValue(PEM)
    await wrapper.get('[data-testid="pki-trust-import-organization"]').setValue('org-b')
    await wrapper.get('[data-testid="pki-trust-import-submit"]').trigger('click')
    await flushPromises()
    expect(importTrustedCa).toHaveBeenLastCalledWith(PEM, 'ad', '', 'org-b')
  })
})

// The page wires the names and the bind action (source check: the page itself needs the Nuxt session).
describe('the PKI page', () => {
  it('passes organisation names and setTrustOrganization to the table', async () => {
    const fs = await import('node:fs')
    const path = await import('node:path')
    const page = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/admin/pki/index.vue'), 'utf8')
    expect(page).toContain(':organizations="organizationNames"')
    expect(page).toContain(':set-trust-organization="pki.setTrustOrganization"')
  })
})
