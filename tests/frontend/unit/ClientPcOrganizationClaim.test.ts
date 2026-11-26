import { describe, it, expect, vi, beforeEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { ref } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'
import { organizationClaimOf, organizationClaimView } from '../../../src/frontend/web/app/utils/clientPcClaim'
import ClientPcOrganizationClaim from '~/components/controllers/ClientPcOrganizationClaim.vue'

const session = { canAdministerSystem: ref(true), activeOrg: ref<{ id: string } | null>(null) }
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  return { ...actual, useAuthSession: () => session }
})
vi.mock('~/composables/useOrganizationNames', () => ({
  useOrganizationNames: () => ({ names: ref({ 'org-a': 'Plant A' }), organizationLabel: (id: string) => (id === 'org-a' ? 'Plant A' : id) })
}))
const fetchMock = vi.fn()
beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('$fetch', fetchMock)
  session.canAdministerSystem.value = true
  session.activeOrg.value = null
})

// Review r9 B-4: an organisation user's pre-registration is only a claim. The device's first report adopts the PC
// without an organisation and keeps `systemMetadata.OrganizationClaim = { organizationId, claimedAt }` until a system
// administrator assigns it (`PUT /api/v1/ClientPc/{id}/organization`, which removes the claim; before the first
// report it confirms the claim up front).

const root = path.resolve(__dirname, '../../..')
const claim = { OrganizationClaim: { organizationId: 'org-a', claimedAt: '2026-11-26T08:00:00Z' } }

describe('organizationClaimOf', () => {
  it('reads the claim the backend writes', () => {
    expect(organizationClaimOf(claim)).toEqual({ organizationId: 'org-a', claimedAt: '2026-11-26T08:00:00Z' })
    expect(organizationClaimOf({ OrganizationClaim: { organizationId: 'org-a' } })).toEqual({ organizationId: 'org-a', claimedAt: null })
  })

  it('ignores anything that is not a claim with an organisation', () => {
    for (const meta of [null, undefined, 'x', [], {}, { OrganizationClaim: null }, { OrganizationClaim: 'org-a' }, { OrganizationClaim: { organizationId: '' } }, { OrganizationClaim: { organizationId: 7 } }]) {
      expect(organizationClaimOf(meta)).toBeNull()
    }
  })
})

describe('organizationClaimView', () => {
  const adopted = { organizationId: null, systemMetadata: claim }
  const registered = { organizationId: 'org-a', systemMetadata: claim }

  it('offers system administrators the confirmation, adopted or not yet reported', () => {
    expect(organizationClaimView(adopted, { systemAdministrator: true, organizationId: null }))
      .toEqual({ action: 'confirm', organizationId: 'org-a', claimedAt: '2026-11-26T08:00:00Z', adopted: true })
    expect(organizationClaimView(registered, { systemAdministrator: true, organizationId: 'org-x' }))
      .toEqual({ action: 'confirm', organizationId: 'org-a', claimedAt: '2026-11-26T08:00:00Z', adopted: false })
  })

  it('tells the claiming organisation it waits, and nobody else anything', () => {
    expect(organizationClaimView(adopted, { systemAdministrator: false, organizationId: 'org-a' })?.action).toBe('wait')
    expect(organizationClaimView(registered, { systemAdministrator: false, organizationId: 'org-a' })).toMatchObject({ action: 'wait', adopted: false })
    expect(organizationClaimView(adopted, { systemAdministrator: false, organizationId: 'org-b' })).toBeNull()
    expect(organizationClaimView(adopted, { systemAdministrator: false, organizationId: null })).toBeNull()
  })

  it('shows nothing without a claim, and nothing for a claim another organisation now holds the PC for', () => {
    expect(organizationClaimView({ organizationId: null, systemMetadata: {} }, { systemAdministrator: true, organizationId: null })).toBeNull()
    expect(organizationClaimView({ organizationId: 'org-b', systemMetadata: claim }, { systemAdministrator: true, organizationId: null })).toBeNull()
    expect(organizationClaimView(null, { systemAdministrator: true, organizationId: null })).toBeNull()
  })
})

describe('client PC pages show the claim', () => {
  const component = fs.readFileSync(path.join(root, 'src/frontend/web/app/components/controllers/ClientPcOrganizationClaim.vue'), 'utf-8')
  const detail = fs.readFileSync(path.join(root, 'src/frontend/web/app/pages/dashboard/clients/[id].vue'), 'utf-8')
  const table = fs.readFileSync(path.join(root, 'src/frontend/web/app/components/controllers/ControllerTable.vue'), 'utf-8')

  it('confirms by assigning the claimed organisation, and shows the server\'s refusal', () => {
    expect(component).toMatch(/apiV1\(`ClientPc\/\$\{encodeURIComponent\(props\.controller\.id\)\}\/organization`, \{\s*method: 'PUT',\s*body: \{ organizationId: view\.value\.organizationId \}/)
    expect(component).toMatch(/fetchErrorMessage\(caught,/)
    expect(component).toContain('Waiting for a system administrator to confirm the organisation')
  })

  it('is on the client PC page and in the list', () => {
    expect(detail).toMatch(/<ClientPcOrganizationClaim[\s\S]{0,120}:controller="controller"/)
    expect(table).toMatch(/<ClientPcOrganizationClaim compact :controller="row"/)
  })
})

describe('ClientPcOrganizationClaim', () => {
  const pc = { id: 'pc 1', organizationId: null, systemMetadata: claim }

  it('confirms the claimed organisation with a PUT and reports it', async () => {
    fetchMock.mockResolvedValue({ changed: true })
    const wrapper = mount(ClientPcOrganizationClaim, { props: { controller: pc } })
    expect(wrapper.get('[data-testid="controller-organization-claim"]').text()).toContain('Plant A registered this PC')
    await wrapper.get('[data-testid="controller-organization-claim-confirm"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/ClientPc/pc%201/organization', { method: 'PUT', body: { organizationId: 'org-a' } })
    expect(wrapper.emitted('confirmed')).toEqual([['org-a']])
  })

  it('shows the server\'s refusal', async () => {
    fetchMock.mockRejectedValue({ statusCode: 409, data: { message: 'The client PC cannot move.' } })
    const wrapper = mount(ClientPcOrganizationClaim, { props: { controller: pc } })
    await wrapper.get('[data-testid="controller-organization-claim-confirm"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="controller-organization-claim-error"]').text()).toBe('The client PC cannot move.')
    expect(wrapper.emitted('confirmed')).toBeUndefined()
  })

  it('tells the claiming organisation it waits, without an action; others see nothing', () => {
    session.canAdministerSystem.value = false
    session.activeOrg.value = { id: 'org-a' }
    const wrapper = mount(ClientPcOrganizationClaim, { props: { controller: pc } })
    expect(wrapper.text()).toContain('Waiting for a system administrator to confirm the organisation')
    expect(wrapper.find('[data-testid="controller-organization-claim-confirm"]').exists()).toBe(false)
    const badge = mount(ClientPcOrganizationClaim, { props: { controller: pc, compact: true } })
    expect(badge.get('[data-testid="controller-organization-claim-badge"]').text()).toBe('Waiting for confirmation')
    session.activeOrg.value = { id: 'org-b' }
    expect(mount(ClientPcOrganizationClaim, { props: { controller: pc } }).html()).not.toContain('controller-organization-claim')
  })
})
