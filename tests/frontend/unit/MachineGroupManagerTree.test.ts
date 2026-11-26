import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import { groupChildrenByParent, rootMachineGroups, machineGroupSubtreeIds, machineTypeOptions } from '~/utils/machineGroupTree'
import type { MachineGroup } from '~/types/maintenance'

vi.mock('~/composables/useAuthSession', () => ({
  useAuthSession: () => ({ userRole: { value: 'system_admin' } })
}))

import MachineGroupManager from '~/components/tickets/MachineGroupManager.vue'
import { pickSearchable } from './helpers/choiceControls'

// Five levels: the old manager rendered three, so sub-lines and cells below them were invisible.
const groups: MachineGroup[] = [
  { id: 'bu', name: 'Battery BU', parentId: null, machineIds: [], groupType: 'BusinessUnit' },
  { id: 'prj', name: 'Project Audi', parentId: 'bu', machineIds: [], groupType: 'Project' },
  { id: 'line', name: 'Line 06', parentId: 'prj', machineIds: [], groupType: 'Line' },
  { id: 'sub', name: 'Sub-line 06A', parentId: 'line', machineIds: ['m-1'], groupType: 'SubLine' },
  { id: 'cell', name: 'Cell 06A-1', parentId: 'sub', machineIds: [], groupType: 'Machine' },
  { id: 'orphan', name: 'Orphan Group', parentId: 'deleted-parent', machineIds: [] }
]
const machines = [
  { id: 'm-1', name: 'Screwer', customIdentifier: 'OP10', machineType: 'Screwing Station' },
  { id: 'm-2', name: 'Gap filler', customIdentifier: 'OP20', machineType: 'Gap Filler' }
]

let fetchMock: ReturnType<typeof vi.fn>

beforeEach(() => {
  fetchMock = vi.fn(async (url: string, opts?: any) => {
    if (url === '/api/machine-groups' && !opts?.method) return groups
    if (url === '/api/machines') return machines
    if (url === '/api/organizations') return [{ id: 'org-1', name: 'Line 06 Org' }]
    return {}
  })
  vi.stubGlobal('$fetch', fetchMock)
})

describe('machine group tree helpers', () => {
  it('builds roots (including orphans) and children of any depth', () => {
    expect(rootMachineGroups(groups).map(g => g.id)).toEqual(['bu', 'orphan'])
    expect(groupChildrenByParent(groups).get('sub')!.map(g => g.id)).toEqual(['cell'])
    expect([...machineGroupSubtreeIds(groups, 'prj')].sort()).toEqual(['cell', 'line', 'prj', 'sub'])
  })

  it('offers the machine types of the real fleet', () => {
    expect(machineTypeOptions(machines, [{ id: 'x', name: 'x', machineIds: [], machineTypes: ['Legacy Type'] }]))
      .toEqual(['Gap Filler', 'Legacy Type', 'Screwing Station'])
  })

  it('is cycle-safe', () => {
    const cyclic: MachineGroup[] = [{ id: 'a', name: 'A', parentId: 'b', machineIds: [] }, { id: 'b', name: 'B', parentId: 'a', machineIds: [] }]
    expect([...machineGroupSubtreeIds(cyclic, 'a')].sort()).toEqual(['a', 'b'])
  })
})

describe('MachineGroupManager', () => {
  it('renders every level of the hierarchy', async () => {
    const wrapper = mount(MachineGroupManager)
    await flushPromises()
    for (const g of groups) expect(wrapper.text()).toContain(g.name)
    expect(wrapper.find('[data-group-id="cell"]').exists()).toBe(true)
  })

  it('asks before deleting and deletes only on confirmation', async () => {
    const wrapper = mount(MachineGroupManager, { attachTo: document.body })
    await flushPromises()
    await wrapper.find('[aria-label="Delete Sub-line 06A"]').trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([, o]) => o?.method === 'DELETE')).toBe(false)
    expect(document.body.textContent).toContain("Delete machine group 'Sub-line 06A'?")
    expect(document.body.textContent).toContain('Its 1 sub-group moves up one level')
    ;(document.querySelector('[data-testid="confirm-action"]') as HTMLButtonElement).click()
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/machinegroup/sub', { method: 'DELETE' })
    wrapper.unmount()
  })

  it('saves group type, members, machine types and owning organisation', async () => {
    const wrapper = mount(MachineGroupManager)
    await flushPromises()
    const vm = wrapper.vm as any
    vm.startEdit(groups[3])
    await flushPromises()
    expect(wrapper.text()).toContain('OP20 - Gap filler')
    await wrapper.find('#mg-group-type').setValue('Line')
    await pickSearchable(wrapper, '#mg-owner', 'Org')
    const boxes = wrapper.findAll('input[type="checkbox"]')
    await boxes[0]!.setValue(true) // OP10 is a member already; OP20 sorts after it
    const gapFiller = wrapper.findAll('label').find(l => l.text().includes('OP20'))!
    await gapFiller.find('input').setValue(true)
    await wrapper.findAll('button').find(b => b.text() === 'Gap Filler')!.trigger('click')
    await wrapper.findAll('button').find(b => b.text() === 'Save Changes')!.trigger('click')
    await flushPromises()
    const patch = fetchMock.mock.calls.find(([, o]) => o?.method === 'PATCH')!
    expect(patch[0]).toBe('/api/machine-groups/sub')
    expect(patch[1].body).toMatchObject({ groupType: 'Line', organizationId: 'org-1', machineTypes: ['Gap Filler'] })
    expect(patch[1].body.machineIds).toContain('m-2')
  })
})
