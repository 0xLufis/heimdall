import { describe, it, expect, vi, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { enumLabel } from '~/utils/enumLabels'

/**
 * UI review r10 (Part A, r8 C2/C3, r9 B4/B5): names on screen, never raw enum names, slugs or record ids. A value the
 * data does not carry is a dash, not a placeholder that reads like data ("Local IPC", "Standard").
 */
const flush = () => new Promise(resolve => setTimeout(resolve, 0))
const web = (p: string) => readFileSync(resolve(__dirname, '../../../src/frontend/web/app', p), 'utf8')

afterEach(() => vi.unstubAllGlobals())

describe('machine-type tags', () => {
  it('reads EOL as an acronym and splits the PascalCase types', () => {
    expect(enumLabel('EOLTester')).toBe('EOL tester')
    expect(enumLabel('ConveyorTransfer')).toBe('Conveyor transfer')
    expect(enumLabel('CncMachining')).toBe('CNC machining')
  })

  it('machine groups tree: labelled types and a machine count in words', async () => {
    const { default: MachineGroupTreeNode } = await import('~/components/tickets/MachineGroupTreeNode.vue')
    const group = { id: 'g1', name: 'NV Line 1', groupType: 'Line', machineIds: ['a', 'b', 'c', 'd', 'e', 'f'], machineTypes: ['ConveyorTransfer', 'EOLTester'] }
    const wrapper = mount(MachineGroupTreeNode, { props: { group: group as any, childrenByParent: new Map(), depth: 0 } })
    const tags = wrapper.findAll('[data-testid="group-machine-type"]').map(t => t.text())
    expect(tags).toEqual(['Conveyor transfer', 'EOL tester'])
    expect(wrapper.get('[data-testid="group-machine-count"]').text()).toBe('6 machines')
  })
})

describe('ticket side panel (TicketDetailWorkbench)', () => {
  const ticket = (over: Record<string, unknown> = {}) => ({
    id: 't-1', organizationId: 'org-a', ticketNumber: 'TKT-000001', title: 'Bead uneven', description: '', status: 'Open', priority: 'High',
    createdAt: '2026-11-20T08:00:00Z', updatedAt: '2026-11-20T08:00:00Z', comments: [], attachments: [], tags: [], ...over
  })
  const stubFetch = () => vi.stubGlobal('$fetch', vi.fn(async (url: string) => (String(url).includes('/task-links')
    ? { ticketId: 't-1', ticketStatus: 'Open', canClose: true, closureBlockedReason: null, links: [] }
    : [])))
  const mountIt = async (over: Record<string, unknown>) => {
    stubFetch()
    const { default: TicketDetailWorkbench } = await import('~/components/tickets/TicketDetailWorkbench.vue')
    const w = mount(TicketDetailWorkbench, { props: { ticket: ticket(over) as any }, global: { stubs: { NuxtLink: { template: '<a><slot /></a>' } } } })
    await flushPromises()
    return w
  }

  it('shows the station name and the handover label, not the station UUID or "ParallelWork"', async () => {
    const w = await mountIt({
      stationId: 'de30de30-d6c3-4c4c-9a9a-000000000030', stationName: 'Trickle Resin Dispensing Cell', machineType: 'Dispenser',
      controllerId: 'nv-ipc-l1-main', isEscalated: true, escalationLevel: 1, escalationHandoverState: 'ParallelWork'
    })
    expect(w.text()).not.toContain('de30de30-d6c3')
    expect(w.text()).not.toContain('ParallelWork')
    expect(w.text()).toContain('Work in parallel')
    expect(w.get('[data-testid="workbench-station-name"]').text()).toBe('Trickle Resin Dispensing Cell')
    expect(w.get('[data-testid="workbench-controller"]').text()).toBe('nv-ipc-l1-main')
  })

  it('a missing controller or type is a dash, never "Local IPC" / "Standard"; no name gives the short marked id', async () => {
    const w = await mountIt({ stationId: 'de30de30-d6c3-4c4c-9a9a-000000000030' })
    expect(w.text()).not.toContain('Local IPC')
    expect(w.text()).not.toContain('Standard')
    expect(w.get('[data-testid="workbench-controller"]').text()).toBe('—')
    expect(w.get('[data-testid="workbench-machine-type"]').text()).toBe('—')
    expect(w.get('[data-testid="workbench-station-name"]').text()).toBe('id de30de30…')
  })
})

describe('pickers', () => {
  it('station picker: options with the machine type, no organisation id or slug', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => [
      { id: 'm-1', name: 'NV-L1-OP030', displayName: 'Trickle Resin Dispensing Cell', customIdentifier: 'NV-L1-OP030', organizationId: 'demo-org-nordvik', machineType: 'Dispenser' }
    ]))
    const { default: MachineSearchCombobox } = await import('~/components/tickets/MachineSearchCombobox.vue')
    const w = mount(MachineSearchCombobox, { props: { modelValue: '', stationName: '' } })
    await flush()
    await w.find('input').trigger('focus')
    const options = w.findAll('[role="option"]')
    expect(options).toHaveLength(1)
    expect(options[0]!.text()).toContain('Dispenser')
    expect(options[0]!.text()).not.toContain('demo-org-nordvik')
    expect(w.find('input').attributes('role')).toBe('combobox')
  })

  it('station picker: a link\'s machine id without a name fills the name and the station context', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => [
      { id: 'm-1', name: 'NV-L1-OP030', displayName: 'Trickle Resin Dispensing Cell', customIdentifier: 'NV-L1-OP030', lineGroupName: 'NV Line 1' }
    ]))
    const { default: MachineSearchCombobox } = await import('~/components/tickets/MachineSearchCombobox.vue')
    const deepLink = mount(MachineSearchCombobox, { props: { modelValue: 'm-1', stationName: '' } })
    await flush()
    expect(deepLink.emitted('update:stationName')?.at(-1)).toEqual(['Trickle Resin Dispensing Cell'])
    expect((deepLink.emitted('select')?.at(-1)?.[0] as any)?.lineGroupName).toBe('NV Line 1')
    // A station the page already named (a pick, a restored draft) is left alone.
    const named = mount(MachineSearchCombobox, { props: { modelValue: 'm-1', stationName: 'Trickle Resin Dispensing Cell' } })
    await flush()
    expect(named.emitted('select')).toBeUndefined()
  })

  it('technician picker: no raw user id next to the name', async () => {
    const { default: SearchableTargetCombobox } = await import('~/components/common/SearchableTargetCombobox.vue')
    const w = mount(SearchableTargetCombobox, {
      props: { modelValue: '', options: [{ id: 'demo-usr-ada', label: 'Ada Ampere (Demo)', sublabel: 'ada.ampere@example.test', badge: 'Maintenance Technician' }] }
    })
    await w.find('input').trigger('focus')
    await w.find('input').setValue('Ada')
    expect(w.text()).toContain('Ada Ampere (Demo)')
    expect(w.text()).not.toContain('demo-usr-ada')
  })

  it('free text in a picker is "Not in the list", not "Undefined / Custom Target"', async () => {
    const { default: SearchableTargetCombobox } = await import('~/components/common/SearchableTargetCombobox.vue')
    const w = mount(SearchableTargetCombobox, { props: { modelValue: '', options: [] } })
    await w.find('input').trigger('focus')
    await w.find('input').setValue('Nils')
    const custom = w.find('[data-testid="combobox-custom-option"]')
    expect(custom.text()).toContain('Not in the list')
    expect(custom.text()).not.toContain('Undefined')
  })
})

describe('new ticket and task pages (source guards)', () => {
  it('new ticket: station context is read-only text from the station (line by name), no free-text id inputs', () => {
    const src = web('pages/dashboard/tickets/new.vue')
    expect(src).not.toContain('v-model="form.groupId"')
    expect(src).not.toContain('v-model="form.controllerId"')
    expect(src).toContain('data-testid="new-ticket-line"')
    expect(src).toContain('m.subLineGroupName || m.lineGroupName')
  })

  it('task page: the organisation by name (organizationLabel), not the stored id', () => {
    const src = web('pages/dashboard/tasks/[id].vue')
    expect(src).toContain("label: t('tasks.page.organisation'), value: organizationLabel(current.organizationId)")
  })
})
