import { describe, it, expect, vi, beforeEach } from 'vitest'

// Grouping-view BFF routes: the personnel group and dedication routes are gone (the browser calls
// /api/v1/Delegation directly); what remains is the machine-group overview that joins groups, machines,
// tickets and dedications. Formerly: thin calls to the delegation API through backendFetch (session bearer +
// organisation), plus the machine-group overview that joins groups, machines, tickets and dedications.
const backendFetch = vi.hoisted(() => vi.fn())
const tickets = vi.hoisted(() => ({ list: [] as any[] }))
const flags = vi.hoisted(() => ({ enableTicketing: true }))
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/ticketAccess', () => ({
  ticketCallerFor: vi.fn(async () => ({ scope: { organizationId: 'org-a', unscoped: false }, headers: {} })),
  loadTicketsForCaller: vi.fn(async () => ({ tickets: tickets.list, backendAvailable: true }))
}))
vi.mock('../../../src/frontend/web/server/utils/featureFlags', () => ({ getFeatureFlags: () => flags, assertModuleEnabled: vi.fn() }))

import overviewGet from '../../../src/frontend/web/server/api/machine-groups/overview.get'
import groupOverviewGet from '../../../src/frontend/web/server/api/machine-groups/[id]/overview.get'

function ev(method: string, params: Record<string, string>, body?: unknown, url = '/api/x') {
  return {
    method,
    context: { params },
    headers: new Headers(),
    node: { req: { method, url, headers: {} }, res: { statusCode: 200, setHeader: () => {}, getHeader: () => undefined } },
    path: url,
    _requestBody: body === undefined ? undefined : JSON.stringify(body)
  } as any
}

const GROUPS = [
  { id: 'bu', name: 'Battery', parentId: null, groupType: 1, machineIdsJson: '[]' },
  { id: 'line', name: 'Line 06', parentId: 'bu', groupType: 3, machineIdsJson: '[]' },
  { id: 'cell', name: 'Cell 2', parentId: 'line', groupType: 4, machineIdsJson: '["m-3"]' }
]
const MACHINES = [
  { id: 'm-1', name: 'OP10', lineGroupId: 'line', status: 'active' },
  { id: 'm-2', name: 'OP20', subLineGroupId: 'cell', status: 'maintenance' },
  { id: 'm-3', name: 'OP30', status: 'active' },
  { id: 'm-4', name: 'Old', lineGroupId: 'line', status: 'decommissioned' }
]
const MATRIX = {
  machineGroups: [], personnelGroups: [{ id: 'pg-1', name: 'Controls A', discipline: 2, memberUserIds: ['u-1'] }], technicians: [],
  cells: [
    { machineGroupId: 'line', targetType: 'group', targetId: 'pg-1', targetName: 'Controls A', isDirect: true, sourceMachineGroupId: 'line', sourceMachineGroupName: 'Line 06', source: 'recipe' },
    { machineGroupId: 'cell', targetType: 'group', targetId: 'pg-1', targetName: 'Controls A', isDirect: false, sourceMachineGroupId: 'line', sourceMachineGroupName: 'Line 06', source: 'recipe' }
  ]
}

beforeEach(() => {
  backendFetch.mockReset()
  flags.enableTicketing = true
  tickets.list = [
    { id: 't-1', status: 'Open', priority: 'Critical', stationId: 'm-2', isLineStop: true, slaDueAt: '2000-01-01T00:00:00Z', title: 'Jam' },
    { id: 't-2', status: 'InProgress', priority: 'Low', stationId: 'm-1', title: 'Noise' },
    { id: 't-3', status: 'Closed', priority: 'High', stationId: 'm-1', title: 'Done' },
    { id: 't-4', status: 'Open', priority: 'Medium', groupId: 'cell', title: 'Cell-wide' }
  ]
  backendFetch.mockImplementation(async (_e: unknown, path: string) => {
    if (path === 'machinegroup') return GROUPS
    if (path === 'machine') return MACHINES
    if (path === 'delegation/dedications/matrix') return MATRIX
    return { ok: path }
  })
})

describe('machine group overview routes', () => {
  it('rolls tickets and station health up the tree', async () => {
    const res: any = await overviewGet(ev('GET', {}))
    expect(res.groups.map((g: any) => g.groupType)).toEqual(['BusinessUnit', 'Line', 'SubLine'])
    expect(res.rollups.bu.machineIds.sort()).toEqual(['m-1', 'm-2', 'm-3'])
    expect(res.rollups.bu).toMatchObject({ openTickets: 3, overdueTickets: 1, criticalTickets: 1, lineStops: 1 })
    expect(res.rollups.bu.health).toEqual({ running: 2, maintenance: 0, alarm: 1, other: 0 })
    expect(res.rollups.cell).toMatchObject({ openTickets: 2, directMachineIds: ['m-2', 'm-3'] })
    expect(res).toMatchObject({ openTicketCount: 3, overdueTicketCount: 1, ticketsAvailable: true, machineCount: 3 })
    expect(res.dedications).toBe(MATRIX)
  })

  it('still renders the tree without the ticketing module', async () => {
    flags.enableTicketing = false
    const res: any = await overviewGet(ev('GET', {}))
    expect(res.ticketsAvailable).toBe(false)
    expect(res.dedications).toBeNull()
    expect(backendFetch.mock.calls.map(c => c[1])).toEqual(['machinegroup', 'machine'])
  })

  it('gives one group its path, sub-groups, stations, tickets and dedications', async () => {
    const res: any = await groupOverviewGet(ev('GET', { id: 'line' }))
    expect(res.path).toEqual([{ id: 'bu', name: 'Battery' }])
    expect(res.children.map((c: any) => c.id)).toEqual(['cell'])
    expect(res.machines.find((m: any) => m.id === 'm-1')).toMatchObject({ isDirectMember: true, openTickets: 1 })
    expect(res.machines.find((m: any) => m.id === 'm-2')).toMatchObject({ isDirectMember: false, openTickets: 1 })
    expect(res.openTickets.map((t: any) => t.id).sort()).toEqual(['t-1', 't-2', 't-4'])
    expect(res.dedications.cells).toHaveLength(1)
    await expect(groupOverviewGet(ev('GET', { id: 'nope' }))).rejects.toMatchObject({ statusCode: 404 })
  })
})
