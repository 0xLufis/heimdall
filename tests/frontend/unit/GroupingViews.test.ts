import fs from 'node:fs'
import path from 'node:path'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'


const auth = vi.hoisted(() => ({ role: 'group_leader' }))
const routeState = vi.hoisted(() => ({ params: {} as Record<string, string>, query: {} as Record<string, string> }))
vi.mock('~/composables/useAuthSession', async () => {
  const { ref: vueRef } = await import('vue')
  return { useAuthSession: () => ({ userRole: vueRef(auth.role), user: vueRef({ id: 'u-me' }) }) }
})
vi.mock('vue-router', () => ({
  useRoute: () => routeState,
  useRouter: () => ({ push: vi.fn(), replace: vi.fn() })
}))
vi.mock('vue-sonner', () => ({ toast: { success: vi.fn(), error: vi.fn() } }))
vi.stubGlobal('definePageMeta', () => {})

import DedicationMatrixBoard from '~/components/groups/DedicationMatrixBoard.vue'
import MachineGroupOverview from '~/components/groups/MachineGroupOverview.vue'
import PersonnelGroupsPage from '~/pages/dashboard/personnel-groups/index.vue'
import PersonnelGroupPage from '~/pages/dashboard/personnel-groups/[id].vue'
import DedicationsPage from '~/pages/dashboard/dedications.vue'
import { buildGroupRollups, ancestorGroupIds } from '~/utils/groupRollup'
import {
  cellSourceLabel, coveredMachineGroupCount, directMachineGroupsOf, disciplineName, initials, matrixRows, technicianCoverage
} from '~/utils/dedicationMatrix'
import type { DedicationMatrix } from '~/types/groups'

const stubs = { NuxtLink: { props: ['to'], template: '<a :href="typeof to === \'string\' ? to : to.path"><slot /></a>' } }

const MATRIX: DedicationMatrix = {
  machineGroups: [
    { id: 'line', name: 'Line 06', parentId: null, groupType: 'Line', directMachineCount: 2 },
    { id: 'cell', name: 'Cell 2', parentId: 'line', groupType: 'SubLine', directMachineCount: 1 },
    { id: 'aoi', name: 'AOI Fleet', parentId: null, groupType: 'Technological', directMachineCount: 0 }
  ],
  personnelGroups: [
    { id: 'pg-1', name: 'Controls A', discipline: 2, shiftPattern: 'Shift 1', memberUserIds: ['u-1'] },
    { id: 'pg-2', name: 'Mechanics', discipline: 1, memberUserIds: [] }
  ],
  technicians: [
    { userId: 'u-1', userName: 'Anna Kiss', personnelGroupIds: ['pg-1'] },
    { userId: 'u-2', userName: 'Béla Nagy', personnelGroupIds: [] }
  ],
  cells: [
    { machineGroupId: 'line', targetType: 'group', targetId: 'pg-1', targetName: 'Controls A', isDirect: true, sourceMachineGroupId: 'line', sourceMachineGroupName: 'Line 06', source: 'recipe', recipeId: 'r-1', recipeName: 'Controls A → Line 06' },
    { machineGroupId: 'cell', targetType: 'group', targetId: 'pg-1', targetName: 'Controls A', isDirect: false, sourceMachineGroupId: 'line', sourceMachineGroupName: 'Line 06', source: 'recipe', recipeId: 'r-1', recipeName: 'Controls A → Line 06' },
    { machineGroupId: 'cell', targetType: 'person', targetId: 'u-2', targetName: 'Béla Nagy', isDirect: true, sourceMachineGroupId: 'cell', sourceMachineGroupName: 'Cell 2', source: 'group_lead' }
  ]
}

const GROUPS = [
  {
    id: 'pg-1', name: 'Controls A', description: 'PLC team', discipline: 2, shiftPattern: 'Shift 1', organizationId: 'org-a',
    memberUserIds: ['u-1'], members: [{ userId: 'u-1', userName: 'Anna Kiss', email: 'anna@a.test', role: 'technician', joinedAt: '2026-11-01T00:00:00Z' }]
  },
  { id: 'pg-2', name: 'Mechanics', discipline: 1, shiftPattern: 'Shift 2', organizationId: 'org-a', memberUserIds: [], members: [] }
]

let fetchMock: ReturnType<typeof vi.fn>
beforeEach(() => {
  auth.role = 'group_leader'
  routeState.params = {}
  routeState.query = {}
  fetchMock = vi.fn(async (url: string, opts?: any) => {
    if (url === '/api/v1/Delegation/groups' && !opts) return GROUPS
    if (url === '/api/v1/Delegation/dedications/matrix') return MATRIX
    if (url === '/api/v1/Technician/candidates') return [{ id: 'u-1', name: 'Anna Kiss' }, { id: 'u-3', name: 'Csaba Tóth', role: 'technician' }]
    if (url === '/api/v1/Delegation/groups/pg-1' && !opts) return { ...GROUPS[0], recipeDedications: [{ recipeId: 'r-1', recipeName: 'Controls A → Line 06', discipline: 2, isActive: true, role: 'primary', machineGroups: [{ id: 'line', name: 'Line 06', groupType: 'Line' }] }], machineDedications: [] }
    if (url === '/api/v1/Delegation/groups/pg-1/members') return { ...GROUPS[0], members: [...GROUPS[0]!.members, { userId: 'u-3', userName: 'Csaba Tóth' }], memberUserIds: ['u-1', 'u-3'], recipeDedications: [], machineDedications: [] }
    if (url.startsWith('/api/v1/Delegation/groups/pg-1/members/')) return { ...GROUPS[0], members: [], memberUserIds: [], recipeDedications: [], machineDedications: [] }
    if (url === '/api/machine-groups/overview') return {
      groups: [{ id: 'line', name: 'Line 06', groupType: 'Line', parentId: null }, { id: 'cell', name: 'Cell 2', groupType: 'SubLine', parentId: 'line' }],
      rollups: {
        line: { groupId: 'line', directMachineIds: ['m-1'], machineIds: ['m-1', 'm-2'], openTickets: 3, overdueTickets: 1, criticalTickets: 1, lineStops: 0, health: { running: 1, maintenance: 0, alarm: 1, other: 0 } },
        cell: { groupId: 'cell', directMachineIds: ['m-2'], machineIds: ['m-2'], openTickets: 1, overdueTickets: 0, criticalTickets: 1, lineStops: 0, health: { running: 0, maintenance: 0, alarm: 1, other: 0 } }
      },
      machineCount: 2, openTicketCount: 3, overdueTicketCount: 1, ticketsAvailable: true, dedications: MATRIX
    }
    return {}
  })
  vi.stubGlobal('$fetch', fetchMock)
})

describe('grouping utilities', () => {
  it('orders matrix rows as a tree with depths', () => {
    expect(matrixRows(MATRIX.machineGroups).map(r => [r.group.id, r.depth, r.hasChildren])).toEqual([
      ['aoi', 0, false], ['line', 0, true], ['cell', 1, false]
    ])
  })

  it('keeps a group reachable through a parent cycle', () => {
    const rows = matrixRows([{ id: 'a', name: 'A', parentId: 'b', groupType: 'Manual', directMachineCount: 0 }, { id: 'b', name: 'B', parentId: 'a', groupType: 'Manual', directMachineCount: 0 }])
    expect(rows.map(r => r.group.id).sort()).toEqual(['a', 'b'])
    expect(ancestorGroupIds([{ id: 'a', name: 'A', parentId: 'b' }, { id: 'b', name: 'B', parentId: 'a' }], 'a')).toEqual(['b'])
  })

  it('covers a technician through their team when they have no own dedication', () => {
    const viaTeam = technicianCoverage(MATRIX, 'cell', 'u-1')
    expect(viaTeam).toHaveLength(1)
    expect(viaTeam[0]!.viaGroup).toEqual({ id: 'pg-1', name: 'Controls A' })
    expect(viaTeam[0]!.cell.isDirect).toBe(false)
    const own = technicianCoverage(MATRIX, 'cell', 'u-2')
    expect(own[0]!.viaGroup).toBeUndefined()
    expect(technicianCoverage(MATRIX, 'aoi', 'u-1')).toEqual([])
  })

  it('summarises a team\'s dedications and labels cell sources', () => {
    expect(directMachineGroupsOf(MATRIX, 'pg-1')).toEqual([{ id: 'line', name: 'Line 06', recipeName: 'Controls A → Line 06' }])
    expect(coveredMachineGroupCount(MATRIX, 'pg-1')).toBe(2)
    expect(cellSourceLabel(MATRIX.cells[1]!)).toBe('Inherited from Line 06 · Recipe Controls A → Line 06')
    expect(cellSourceLabel(MATRIX.cells[2]!)).toBe('Direct · Group lead')
    expect(disciplineName(2)).toBe('Controls')
    expect(disciplineName(12345)).toBe('General')
    expect(initials('Anna Kiss')).toBe('AK')
    expect(initials('Nils Newton (Demo)')).toBe('NN')
    expect(initials('(Demo)')).toBe('?')
  })

  it('rolls up technology fleets and leaves retired stations out', () => {
    const rollups = buildGroupRollups(
      [{ id: 'fleet', name: 'AOI', groupType: 'Technological', technologyKey: 'AOI' }],
      [{ id: 'm-1', machineType: 'aoi', status: 'active' }, { id: 'm-2', technologies: ['AOI'], status: 'idle' }, { id: 'm-3', machineType: 'AOI', status: 'dismantled' }],
      [{ id: 't', status: 'Open', stationId: 'm-2', slaDueAt: '2999-01-01T00:00:00Z' }]
    )
    expect(rollups.fleet!.machineIds).toEqual(['m-1', 'm-2'])
    expect(rollups.fleet!.health).toEqual({ running: 1, maintenance: 0, alarm: 0, other: 1 })
    expect(rollups.fleet!.overdueTickets).toBe(0)
  })
})

describe('DedicationMatrixBoard', () => {
  it('shows direct, inherited and empty cells and emits dedicate / remove', async () => {
    const wrapper = mount(DedicationMatrixBoard, { props: { matrix: MATRIX, mode: 'groups', canManage: true }, global: { stubs } })
    const states = wrapper.findAll('[data-testid="board-row"]').map(r => r.findAll('button[data-state]').map(b => b.attributes('data-state')))
    expect(states).toEqual([['empty', 'empty'], ['direct', 'empty'], ['inherited', 'empty']])

    const lineRow = wrapper.findAll('[data-testid="board-row"]')[1]!
    await lineRow.findAll('button[data-state]')[0]!.trigger('click')
    expect(wrapper.emitted('remove')![0]).toEqual(['line', 'group', 'pg-1', 'Controls A'])
    await lineRow.findAll('button[data-state]')[1]!.trigger('click')
    expect(wrapper.emitted('dedicate')![0]).toEqual(['line', 'group', 'pg-2', 'Mechanics'])

    // Collapsing Line 06 hides its sub-group.
    await wrapper.find('button[aria-label="Collapse Line 06"]').trigger('click')
    expect(wrapper.findAll('[data-testid="board-row"]')).toHaveLength(2)
  })

  it('shows team coverage and group leads in the technicians view, read only without the permission', async () => {
    const wrapper = mount(DedicationMatrixBoard, { props: { matrix: MATRIX, mode: 'technicians', canManage: false }, global: { stubs } })
    const cellRow = wrapper.findAll('[data-testid="board-row"]')[2]!
    const buttons = cellRow.findAll('button[data-state]')
    expect(buttons.map(b => b.attributes('data-state'))).toEqual(['team', 'direct'])
    expect(buttons[0]!.text()).toContain('Controls A')
    await buttons[1]!.trigger('click')
    expect(wrapper.emitted('remove')).toBeUndefined()
    expect(wrapper.findAll('button[data-state="empty"]').every(b => b.attributes('disabled') !== undefined)).toBe(true)
  })

  it('filters to uncovered machine groups', () => {
    const wrapper = mount(DedicationMatrixBoard, { props: { matrix: MATRIX, mode: 'groups', canManage: true, uncoveredOnly: true }, global: { stubs } })
    expect(wrapper.findAll('[data-testid="board-row"]').map(r => r.text())).toEqual([expect.stringContaining('AOI Fleet')])
  })
})

describe('personnel groups pages', () => {
  it('lists teams with members and dedications and filters them', async () => {
    const wrapper = mount(PersonnelGroupsPage, { global: { stubs } })
    await flushPromises()
    // A table by default, like the other lists: one row per team, linked to its page.
    const table = wrapper.get('[data-testid="personnel-group-table"]')
    expect(wrapper.find('[data-testid="personnel-group-card"]').exists()).toBe(false)
    const rows = table.findAll('tr[data-row-key]')
    expect(rows).toHaveLength(2)
    expect(rows[0]!.text()).toContain('Controls')
    expect(rows[0]!.text()).toContain('Line 06')
    expect(rows[1]!.text()).toContain('No machine-group dedication')
    expect(table.findAll('a').map(a => a.attributes('href'))).toContain('/dashboard/personnel-groups/pg-1')

    // The cards are one click away.
    await wrapper.get('[data-testid="group-view"]').findAll('button')[1]!.trigger('click')
    const cards = wrapper.findAll('[data-testid="personnel-group-card"]')
    expect(cards).toHaveLength(2)
    expect(cards[0]!.text()).toContain('Controls')
    expect(cards[0]!.text()).toContain('Line 06')
    expect(cards[1]!.text()).toContain('No machine-group dedication')
    expect(wrapper.find('[data-testid="create-group"]').exists()).toBe(true)

    await wrapper.find('input[aria-label="Search teams or members"]').setValue('anna')
    expect(wrapper.findAll('[data-testid="personnel-group-card"]')).toHaveLength(1)
  })

  it('hides the create action from people without delegation management', async () => {
    auth.role = 'technician'
    const wrapper = mount(PersonnelGroupsPage, { global: { stubs } })
    await flushPromises()
    expect(wrapper.find('[data-testid="create-group"]').exists()).toBe(false)
  })

  it('shows a team, adds and removes members, and lists direct and inherited coverage', async () => {
    routeState.params = { id: 'pg-1' }
    const wrapper = mount(PersonnelGroupPage, { global: { stubs } })
    await flushPromises()
    expect(wrapper.find('[data-testid="group-title"]').text()).toBe('Controls A')
    expect(wrapper.findAll('[data-testid="member-row"]')).toHaveLength(1)
    expect(wrapper.findAll('[data-testid="coverage-row"]').map(r => r.text())).toEqual([
      expect.stringContaining('Direct'), expect.stringContaining('via Line 06')
    ])

    // The picker offers only people who are not members yet.
    await wrapper.find('[data-testid="member-picker"]').trigger('click')
    await flushPromises()
    const listId = wrapper.find('[data-testid="member-picker"]').attributes('aria-controls')
    const options = Array.from(document.querySelectorAll(`[id="${listId}"] [role="option"]`)).map(o => o.textContent?.trim())
    expect(options).toEqual(['Csaba TóthMaintenance Technician'])
    ;(document.querySelector(`[id="${listId}"] [role="option"]`) as HTMLElement).click()
    await flushPromises()
    await wrapper.find('[data-testid="add-member"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/Delegation/groups/pg-1/members', { method: 'POST', body: { userId: 'u-3', userName: 'Csaba Tóth' } })
    expect(wrapper.findAll('[data-testid="member-row"]')).toHaveLength(2)

    await wrapper.find('button[aria-label="Remove Anna Kiss"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/Delegation/groups/pg-1/members/u-1', { method: 'DELETE' })
  })
})

describe('dedications page', () => {
  it('loads the board and dedicates from a cell', async () => {
    const wrapper = mount(DedicationsPage, { global: { stubs: { ...stubs, StationCoverageLookup: true } } })
    await flushPromises()
    expect(wrapper.text()).toContain('Without any dedication')
    const empty = wrapper.findAll('[data-testid="board-row"]')[0]!.find('button[data-state="empty"]')
    await empty.trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/Delegation/dedications/machine-group', { method: 'POST', body: { machineGroupId: 'aoi', targetType: 'group', targetId: 'pg-1', targetName: 'Controls A' } })
    // The board reloads after the change.
    expect(fetchMock.mock.calls.filter(c => c[0] === '/api/v1/Delegation/dedications/matrix')).toHaveLength(2)
  })
})

describe('machine group overview', () => {
  it('renders the tree with roll-ups and dedicated teams', async () => {
    const wrapper = mount(MachineGroupOverview, { global: { stubs } })
    await flushPromises()
    const nodes = wrapper.findAll('[data-testid="overview-node"]')
    expect(nodes).toHaveLength(2)
    expect(nodes[0]!.text()).toContain('3 open tickets')
    expect(nodes[0]!.text()).toContain('Controls A')
    expect(nodes[1]!.text()).toContain('Béla Nagy')

    await wrapper.find('input[aria-label="Search groups"]').setValue('cell')
    // A match keeps its ancestors.
    expect(wrapper.findAll('[data-testid="overview-node"]')).toHaveLength(2)
    await wrapper.find('input[aria-label="Search groups"]').setValue('nothing')
    expect(wrapper.text()).toContain('No group matches the filters.')
  })
})

describe('grouping pages render skeletons for their first load', () => {
  const read = (rel: string) => fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app', rel), 'utf-8')
  it.each([
    ['pages/dashboard/personnel-groups/index.vue', /SkeletonTable v-if="showSkeleton && view === 'table'"/],
    ['pages/dashboard/personnel-groups/[id].vue', /SkeletonPanes v-if="showSkeleton" layout="detail"/],
    ['pages/dashboard/dedications.vue', /SkeletonTable v-if="showSkeleton"/],
    ['pages/dashboard/machine-groups/[id].vue', /template v-if="showSkeleton"/],
    ['components/groups/MachineGroupOverview.vue', /SkeletonCardGrid v-if="showSkeleton"/]
  ])('%s', (file, pattern) => {
    expect(read(file)).toMatch(pattern)
  })
})

