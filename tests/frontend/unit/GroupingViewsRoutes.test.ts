import { describe, it, expect, vi, beforeEach } from 'vitest'

// Grouping-view BFF routes: thin calls to the delegation API through backendFetch (session bearer +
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

import groupGet from '../../../src/frontend/web/server/api/personnel/groups/[id].get'
import groupPut from '../../../src/frontend/web/server/api/personnel/groups/[id].put'
import memberPost from '../../../src/frontend/web/server/api/personnel/groups/[id]/members.post'
import memberDelete from '../../../src/frontend/web/server/api/personnel/groups/[id]/members/[userId].delete'
import matrixGet from '../../../src/frontend/web/server/api/dedications/matrix.get'
import dedicatePost from '../../../src/frontend/web/server/api/dedications/machine-group.post'
import dedicateDelete from '../../../src/frontend/web/server/api/dedications/machine-group/[id].delete'
import coverageGet from '../../../src/frontend/web/server/api/dedications/coverage/[machineId].get'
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

describe('personnel group routes', () => {
  it('reads one group by id', async () => {
    await groupGet(ev('GET', { id: 'pg 1' }))
    expect(backendFetch.mock.calls[0]![1]).toBe('delegation/groups/pg%201')
  })

  it('updates only the editable fields and refuses an empty name', async () => {
    await groupPut(ev('PUT', { id: 'pg-1' }, { name: ' Night ', discipline: 2, shiftPattern: 'Shift 3', organizationId: 'org-victim', id: 'x' }))
    const [, path, opts] = backendFetch.mock.calls[0]!
    expect(path).toBe('delegation/groups/pg-1')
    expect(opts).toEqual({ method: 'PUT', body: { name: 'Night', description: null, discipline: 2, shiftPattern: 'Shift 3' } })
    await expect(groupPut(ev('PUT', { id: 'pg-1' }, { name: '  ' }))).rejects.toMatchObject({ statusCode: 400 })
    expect(backendFetch).toHaveBeenCalledTimes(1)
  })

  it('adds and removes members', async () => {
    await memberPost(ev('POST', { id: 'pg-1' }, { userId: 'u-7', userName: 'Anna' }))
    expect(backendFetch.mock.calls[0]!.slice(1)).toEqual(['delegation/groups/pg-1/members', { method: 'POST', body: { userId: 'u-7', userName: 'Anna' } }])
    await memberDelete(ev('DELETE', { id: 'pg-1', userId: 'u/7' }))
    expect(backendFetch.mock.calls[1]!.slice(1)).toEqual(['delegation/groups/pg-1/members/u%2F7', { method: 'DELETE' }])
    await expect(memberPost(ev('POST', { id: 'pg-1' }, {}))).rejects.toMatchObject({ statusCode: 400 })
  })
})

describe('dedication routes', () => {
  it('reads the board', async () => {
    expect(await matrixGet(ev('GET', {}))).toBe(MATRIX)
  })

  it('dedicates a team or a technician to a machine group', async () => {
    await dedicatePost(ev('POST', {}, { machineGroupId: 'line', targetType: 'person', targetId: 'u-1', targetName: 'Anna' }))
    expect(backendFetch.mock.calls[0]!.slice(1)).toEqual(['delegation/dedications/machine-group', {
      method: 'POST', body: { machineGroupId: 'line', targetType: 'person', targetId: 'u-1', targetName: 'Anna' }
    }])
    await dedicatePost(ev('POST', {}, { machineGroupId: 'line', targetType: 'anything', targetId: 'pg-1' }))
    expect((backendFetch.mock.calls[1]![2] as any).body.targetType).toBe('group')
    await expect(dedicatePost(ev('POST', {}, { machineGroupId: 'line' }))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('removes a dedication with the target in the query', async () => {
    await dedicateDelete(ev('DELETE', { id: 'line' }, undefined, '/api/dedications/machine-group/line?targetType=group&targetId=pg-1'))
    expect(backendFetch.mock.calls[0]!.slice(1)).toEqual(['delegation/dedications/machine-group/line', { method: 'DELETE', query: { targetType: 'group', targetId: 'pg-1' } }])
    await expect(dedicateDelete(ev('DELETE', { id: 'line' }, undefined, '/api/dedications/machine-group/line'))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('answers "who covers" with the backend resolution and the station dedications', async () => {
    const res: any = await coverageGet(ev('GET', { machineId: 'm-1' }, undefined, '/api/dedications/coverage/m-1?discipline=2&scheduleType=4'))
    const paths = backendFetch.mock.calls.map(c => c[1])
    expect(paths).toEqual(['delegation/resolve/m-1', 'delegation/machine/m-1/dedications'])
    expect(backendFetch.mock.calls[0]![2]).toEqual({ query: { discipline: 2, scheduleType: 4 } })
    expect(res.resolved).toEqual({ ok: 'delegation/resolve/m-1' })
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
