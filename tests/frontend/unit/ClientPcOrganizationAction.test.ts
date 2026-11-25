import { describe, it, expect, vi, beforeEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import ClientPcOrganizationAction from '~/components/controllers/ClientPcOrganizationAction.vue'

/**
 * The client PC page's organisation action (Y1 org-assign): system administrators assign an organisation-less
 * PC to an organisation or move it to another through `PUT /api/proxy/v1/ClientPc/{id}/organization`; a
 * refused move (409) shows the backend's reasons.
 */
const repo = path.resolve(__dirname, '../../..')
const fetchMock = vi.fn()

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('$fetch', fetchMock)
})

const organizations = { 'org-a': 'Plant A', 'org-b': 'Plant B' }

describe('client PC organisation action', () => {
  it('assigns an organisation-less PC with a PUT and reports the move', async () => {
    fetchMock.mockResolvedValue({ changed: true })
    const wrapper = mount(ClientPcOrganizationAction, { props: { controllerId: 'pc 1', organizationId: null, organizations } })
    expect(wrapper.get('[data-testid="controller-organization-submit"]').text()).toBe('Assign')
    expect((wrapper.get('[data-testid="controller-organization-submit"]').element as HTMLButtonElement).disabled).toBe(true)
    await wrapper.get('select').setValue('org-b')
    await wrapper.get('[data-testid="controller-organization-submit"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/proxy/v1/ClientPc/pc%201/organization', { method: 'PUT', body: { organizationId: 'org-b' } })
    expect(wrapper.emitted('moved')).toEqual([['org-b']])
  })

  it('offers only other organisations for a move and shows why the backend refused it', async () => {
    fetchMock.mockRejectedValue({ statusCode: 409, data: { message: 'The client PC cannot move.', details: 'A moved station is in machine group g (Line 6) of organisation org-a.' } })
    const wrapper = mount(ClientPcOrganizationAction, { props: { controllerId: 'pc-1', organizationId: 'org-a', organizations } })
    expect(wrapper.get('[data-testid="controller-organization-submit"]').text()).toBe('Move')
    const options = wrapper.findAll('option').map(o => o.attributes('value'))
    expect(options).toEqual(['', 'org-b'])
    await wrapper.get('select').setValue('org-b')
    await wrapper.get('[data-testid="controller-organization-submit"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="controller-organization-error"]').text()).toBe('The client PC cannot move.')
    expect(wrapper.get('[data-testid="controller-organization-conflicts"]').text()).toContain('Line 6')
    expect(wrapper.emitted('moved')).toBeUndefined()
  })

  it('is on the client PC page for system administrators only, matching the backend policy', () => {
    const page = fs.readFileSync(path.join(repo, 'src/frontend/web/app/pages/dashboard/clients/[id].vue'), 'utf8')
    expect(page).toMatch(/<ClientPcOrganizationAction\s+v-if="canAdministerSystem"/)
    const controller = fs.readFileSync(path.join(repo, 'src/backend/Heimdall.Backend.Api/Controllers/V1/ClientPcController.cs'), 'utf8')
    expect(controller).toMatch(/\[HttpPut\("\{id:guid\}\/organization"\)\]\s*\[Authorize\(Policy = Heimdall\.Contracts\.Security\.AuthorizationPolicies\.SystemAdministration\)\]/)
  })
})
