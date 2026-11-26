import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'

/**
 * The station page (/dashboard/machines/<ref>) and the controller page (/dashboard/clients/<ref>):
 * they render their entity from the directory, resolve every kind of reference, say "not found" and
 * "no access" as whole-page states, keep the tab in the URL and link to the related entities.
 * Heavy children (3D twin, live telemetry, modals) are replaced by probes.
 */
const probe = (name: string, props: string[] = []) => ({
  default: defineComponent({ name, props, setup: (p: any) => () => h('div', { [`data-${name.toLowerCase()}`]: '', 'data-station': p.stationId || p.machine?.id || p.controller?.id || '' }) })
})
vi.mock('~/components/machines/station/StationLivePanel.vue', () => probe('LivePanel', ['stationId', 'handle', 'lineId']))
vi.mock('~/components/machines/station/StationControllersPanel.vue', () => probe('ControllersPanel', ['machine', 'tree']))
vi.mock('~/components/machines/station/StationHardwareTree.vue', () => probe('HardwareTree', ['machine', 'tree', 'loading']))
vi.mock('~/components/machines/station/StationTwinPanel.vue', () => probe('TwinPanel', ['machine', 'tree', 'height']))
vi.mock('~/components/machines/station/StationLifecyclePanel.vue', () => probe('LifecyclePanel', ['machine']))
vi.mock('~/components/machines/station/StationDedicationsPanel.vue', () => probe('DedicationsPanel', ['machine', 'active']))
vi.mock('~/components/inventory/StationPhysicalView.vue', () => probe('PhysicalView', ['stationId', 'stationName']))
vi.mock('~/components/lua/DynamicUiExtensions.vue', () => probe('LuaExtensions', ['zone', 'context', 'station']))
vi.mock('~/components/charts/TimeSeriesChart.vue', () => probe('Chart', ['points', 'label']))
vi.mock('~/components/controllers/AgentLifecycleTimeline.vue', () => probe('LifecycleTimeline', ['entries', 'state', 'hasMore', 'loading']))
vi.mock('~/components/controllers/PlcDriverHealthPanel.vue', () => probe('PlcDrivers', ['systemMetadata']))
vi.mock('~/components/controllers/ControllerCommandModal.vue', () => probe('CommandModal', ['controller', 'open']))
vi.mock('~/components/controllers/RemoteQuickViewModal.vue', () => probe('RemoteModal', ['controller', 'open']))
vi.mock('~/components/diagnostics/AgentCrashReportsPanel.vue', () => probe('CrashReports', ['clientPcId']))
vi.mock('~/components/dashboard/MapPinningDialog.vue', () => probe('PinDialog', ['open']))
// An engineering administrator: endpoint management and remote execution are allowed.
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  const { ref: vueRef } = await import('vue')
  const session = {
    user: vueRef({ id: 'u-admin', name: 'Admin' }), userRole: vueRef('system_admin'), dedicationTier: vueRef('manager'), simulatedPersona: vueRef(null),
    canManageEndpoints: vueRef(true), canExecuteRemote: vueRef(true), isAdmin: vueRef(true), isSystemAdmin: vueRef(true), canAdministerSystem: vueRef(true)
  }
  return { ...actual, useAuthSession: () => session }
})
vi.mock('~/services/maintenance', () => ({ getMaintenanceService: () => ({ subscribeToEvents: () => () => {} }) }))

const ACTIVE = '008ed0dd-9223-54b8-a191-8d76b5af4f3f'
const RETIRED = '52975097-411e-5e6a-b710-b6c64bb90800'
const CTRL = 'd6e62c91-5a97-52fe-b4b5-58d5aebb52d7'
const machines = [
  {
    id: ACTIVE, name: 'L01-OP100', displayName: 'L01-OP100 – Cover Fastener', customIdentifier: 'LINE-01-OP100', pinnedObjectHandle: 'L01-OP100',
    status: 'active', machineType: 'FasteningStation', organizationId: 'org-line-01',
    lineGroupId: 'g-line', lineGroupName: 'Line 01', projectGroupId: 'g-proj', projectGroupName: 'Audi', businessUnitGroupId: 'g-bu', businessUnitGroupName: 'Giga-01',
    owner: 'Olga Owner', ownerUserId: 'usr-owner', spoc: 'Sam Spoc', spocUserId: 'usr-spoc',
    controllers: [{ id: CTRL, hostname: 'IPC-L01-MAIN', name: 'IPC-L01-MAIN' }],
    responsibleTeams: [{ id: 'team-1', name: 'Tooling' }], subMachines: []
  },
  { id: RETIRED, name: 'L03-OP050', displayName: 'Vision Cell', customIdentifier: 'LINE-03-OP050', status: 'decommissioned', decommissionReason: 'End of life', decommissionDate: '2026-10-01T00:00:00Z', machineType: 'Vision', controllers: [], responsibleTeams: [], subMachines: [] }
]
const tickets = [
  { id: 't-1', ticketNumber: 'TKT-000001', title: 'Spindle torque alarm', status: 'Open', priority: 'High', stationId: ACTIVE, createdAt: '2026-11-15T10:00:00Z', isLineStop: true },
  { id: 't-2', ticketNumber: 'TKT-000002', title: 'Lubrication', status: 'Closed', priority: 'Low', stationId: ACTIVE, createdAt: '2026-11-10T10:00:00Z' },
  { id: 't-3', ticketNumber: 'TKT-000003', title: 'Other station', status: 'Open', priority: 'Low', stationId: 'somewhere-else', createdAt: '2026-11-15T10:00:00Z' },
  { id: 't-4', ticketNumber: 'TKT-000004', title: 'Tagged by identifier', status: 'InProgress', priority: 'Medium', stationId: 'LINE-01-OP100', createdAt: '2026-11-15T11:00:00Z' }
]
const controllersRaw = [
  {
    id: CTRL, hostname: 'IPC-L01-MAIN', name: 'IPC-L01-MAIN', macAddress: '02:65:54:01:65:02', lastOnline: new Date().toISOString(), organizationId: 'org-line-01',
    pinnedObjectHandle: 'L01-OP010', machines: [{ id: ACTIVE, name: 'L01-OP100', customIdentifier: 'LINE-01-OP100' }],
    responsibleTeams: [{ id: 'team-1', name: 'Tooling' }], inventoryItems: [{ id: 'i-1', name: 'Real-Time Metrics', itemType: 'PcHardware', metadata: { CpuLoad: '62%' } }],
    systemMetadata: { IPAddress: '192.168.101.12', OperatingSystem: 'Windows 10 IoT', VlanId: 101, Model: 'C6030', InstalledPackages: [{ Name: 'TwinCAT', Version: '3.1' }] },
    resourceAverages: { cpuUsageAverage: 41.3, ramUsageAverage: 55.1 }, freeDiskSpace: { totalFreeGB: 120, osDriveFreeGB: 8.5, drives: { 'C:': 8.5 } }
  },
  { id: 'c-2', hostname: 'IPC-SPARE', name: 'IPC-SPARE', macAddress: '02:00:00:00:00:02', lastOnline: '2026-01-01T00:00:00Z', machines: [], responsibleTeams: [], inventoryItems: [] }
]

const hrefOf = (to: any) => typeof to === 'string' ? to : `${to.path}${to.query ? `?${new URLSearchParams(to.query).toString()}` : ''}`
const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (p, { slots }) => () => h('a', { href: hrefOf(p.to) }, slots.default?.()) })
const stubs = { NuxtLink, ClientOnly: { template: '<div><slot /></div>' }, Icon: true }

let fetchMock: ReturnType<typeof vi.fn>
let machinesAnswer: () => Promise<any>
let controllersAnswer: () => Promise<any>
let organizationsAnswer: () => Promise<any>

const mountAt = async (file: 'machines' | 'clients', start: string) => {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: `/dashboard/${file}/:id`, component: { render: () => null } }, { path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push(start)
  await router.isReady()
  const Page = file === 'machines'
    ? (await import('../../../src/frontend/web/app/pages/dashboard/machines/[id].vue')).default
    : (await import('../../../src/frontend/web/app/pages/dashboard/clients/[id].vue')).default
  const wrapper = mount(Page, { global: { plugins: [router], stubs } })
  await flushPromises()
  const hrefs = () => wrapper.findAll('a').map(a => a.attributes('href'))
  return { wrapper, router, hrefs }
}

beforeEach(() => {
  const states = new Map<string, any>()
  vi.stubGlobal('definePageMeta', vi.fn())
  vi.stubGlobal('useState', (key: string, init?: () => any) => {
    if (!states.has(key)) states.set(key, ref(init ? init() : undefined))
    return states.get(key)
  })
  vi.stubGlobal('useHead', vi.fn())
  vi.stubGlobal('useRuntimeConfig', () => ({ public: {} }))
  machinesAnswer = () => Promise.resolve(machines)
  controllersAnswer = () => Promise.resolve(controllersRaw)
  organizationsAnswer = () => Promise.resolve({ success: true, organizations: [{ id: 'org-line-01', name: 'Line 01 Assembly' }] })
  fetchMock = vi.fn((url: string) => {
    if (url === '/api/machines') return machinesAnswer()
    if (url === '/api/tickets') return Promise.resolve({ tickets })
    if (url === '/api/v1/ClientPc') return controllersAnswer()
    if (url === '/api/organizations') return organizationsAnswer()
    if (String(url).includes('/service-logs')) return Promise.resolve([{ id: 'log-1', timestamp: '2026-11-14T20:30:31Z', author: 'MachineController', entryType: 'EmergencyRepair', summary: 'Machine-raised incident ticket created', linkedTicketId: 't-1' }])
    if (String(url).includes('station-tree')) return Promise.resolve({ stationId: ACTIVE, controllers: [{ id: CTRL, hostname: 'IPC-L01-MAIN' }], installedParts: [{ id: 'p-1', name: 'Spindle' }] })
    if (String(url).includes('/api/v1/Machine/')) return Promise.resolve({ criticality: 'Tier2_Major', technologies: ['Fastening'] })
    if (String(url).includes('/api/v1/Delegation/resolve/')) return Promise.resolve({ effectiveAssigneeId: 'usr-31', effectiveAssigneeName: 'Screwy McTorque', effectiveGroupId: 'grp-1', effectiveGroupName: 'Fastening Crew', recipeName: 'Fastening dispatch' })
    if (String(url).includes('/api/v1/escalations/matrix/preview')) return Promise.resolve({ ladder: [{ level: 1, levelId: 'l1', name: 'Shift lead', enabled: true, thresholdMinutes: 30, targetLabel: 'Shift leader', handover: 'Notification', recipients: [{ id: 'usr-9', name: 'Hal' }] }, { level: 4, levelId: 'l4', name: 'Plant', enabled: false, thresholdMinutes: 480, targetLabel: 'Director', handover: 'Notification', recipients: [] }] })
    if (String(url).includes('/agent-events')) return Promise.resolve([{ id: 'e-1', source: 'AgentLifecycle', level: 'Info', message: 'Agent started', timestamp: '2026-11-16T05:09:39Z' }])
    if (url === '/api/v1/analytics/station-kpis') return Promise.resolve([])
    return Promise.resolve([])
  })
  vi.stubGlobal('$fetch', fetchMock)
})

describe('the organisation of a client PC or machine (review ui-13)', () => {
  it('reads null, empty and the old backend\'s stand-ins as "no organisation"', async () => {
    const { realOrganizationId, organizationLabel, NO_ORGANIZATION_LABEL } = await import('~/utils/tenantRows')
    for (const none of [null, undefined, '', '  ', 'Heimdall Root', 'Global', 42]) expect(realOrganizationId(none)).toBeNull()
    expect(realOrganizationId(' org-1 ')).toBe('org-1')
    expect(organizationLabel('Heimdall Root', { 'Heimdall Root': 'Invented' })).toBe(NO_ORGANIZATION_LABEL)
    expect(organizationLabel('org-1', { 'org-1': 'Plant Nord' })).toBe('Plant Nord')
    expect(organizationLabel('org-2', { 'org-1': 'Plant Nord' })).toBe('org-2')
  })

  it('the fleet list keeps no stand-in as an organisation id', async () => {
    controllersAnswer = () => Promise.resolve([{ ...controllersRaw[0], organizationId: 'Heimdall Root' }, { ...controllersRaw[1], organizationId: 'org-line-01' }])
    const { useControllers } = await import('~/composables/useControllers')
    const { controllers, fetchControllers } = useControllers({ poll: false })
    await fetchControllers()
    expect(controllers.value.map(c => c.organizationId)).toEqual([null, 'org-line-01'])
  })
})

describe('station page /dashboard/machines/<id>', () => {
  it('renders the station with its header, facts rail and the overview tab', { timeout: 30000 }, async () => {
    const { wrapper, hrefs } = await mountAt('machines', `/dashboard/machines/${ACTIVE}`)
    expect(wrapper.find('[data-testid="machine-title"]').text()).toBe('L01-OP100 – Cover Fastener')
    expect(wrapper.find('[data-testid="machine-status"]').text()).toBe('Active')
    expect(wrapper.find('[data-testid="page-back"]').attributes('href')).toBe('/dashboard/machines')
    // Live telemetry of this station only, and its controllers
    expect(wrapper.find('[data-livepanel]').attributes('data-station')).toBe(ACTIVE)
    expect(wrapper.find('[data-controllerspanel]').exists()).toBe(true)
    // Facts rail: identity, hierarchy with links to the machine groups, ownership with links to the people
    const identity = wrapper.find('[data-testid="machine-identity"]').text()
    expect(identity).toContain('LINE-01-OP100')
    expect(identity).toContain('Tier2 Major')
    expect(hrefs()).toEqual(expect.arrayContaining([
      '/dashboard/machine-groups/g-line', '/dashboard/machine-groups/g-proj', '/dashboard/machine-groups/g-bu',
      '/dashboard/users/usr-owner', '/dashboard/users/usr-spoc', '/dashboard/personnel-groups/team-1',
      `/dashboard/clients/${CTRL}`
    ]))
    // Primary actions
    expect(wrapper.find('[data-testid="machine-new-ticket"]').attributes('href')).toBe(`/dashboard/tickets/new?stationId=${ACTIVE}`)
    expect(hrefs()).toContain('/dashboard/map?stationId=L01-OP100')
  })

  it('names the organisation, and one without as visible to every organisation (review ui-13)', async () => {
    const identity = async () => (await mountAt('machines', `/dashboard/machines/${ACTIVE}`)).wrapper.find('[data-testid="machine-identity"]').text()
    expect(await identity()).toContain('Line 01 Assembly')
    // Older backends answer "Heimdall Root" for a machine without an organisation; newer ones null.
    for (const organizationId of ['Heimdall Root', null]) {
      machinesAnswer = () => Promise.resolve([{ ...machines[0], organizationId }, machines[1]])
      const text = await identity()
      expect(text).toContain('No organisation (visible to every organisation)')
      expect(text).not.toContain('Heimdall Root')
    }
  })

  it('lists the open tickets of this station only (by id or identifier), each linking to the ticket', async () => {
    const { wrapper, hrefs } = await mountAt('machines', `/dashboard/machines/${ACTIVE}`)
    const text = wrapper.text()
    expect(text).toContain('Spindle torque alarm')
    expect(text).toContain('Tagged by identifier')
    expect(text).toContain('Line stop')
    expect(text).not.toContain('Other station')
    expect(text).not.toContain('Lubrication')
    expect(hrefs()).toContain('/dashboard/tickets/t-1')
    expect(wrapper.find('[data-testid="tab-tickets"]').text()).toContain('2')
  })

  it('resolves the custom identifier, the name and the floor-plan handle as well as the id', async () => {
    for (const ref of ['LINE-01-OP100', 'l01-op100', 'L03-OP050']) {
      const { wrapper } = await mountAt('machines', `/dashboard/machines/${ref}`)
      expect(wrapper.find('[data-testid="machine-title"]').exists(), ref).toBe(true)
      wrapper.unmount()
    }
  })

  it('keeps the tab in the URL: ?tab= opens it, switching rewrites the query', async () => {
    const { wrapper, router } = await mountAt('machines', `/dashboard/machines/${ACTIVE}?tab=hardware`)
    expect(wrapper.find('[data-hardwaretree]').exists()).toBe(true)
    expect(wrapper.find('[data-livepanel]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="tab-hardware"]').attributes('aria-selected')).toBe('true')

    await wrapper.find('[data-testid="tab-twin"]').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query).toEqual({ tab: 'twin' })
    expect(wrapper.find('[data-twinpanel]').exists()).toBe(true)
    expect(wrapper.find('[data-physicalview]').attributes('data-station')).toBe(ACTIVE)

    await wrapper.find('[data-testid="tab-overview"]').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe(`/dashboard/machines/${ACTIVE}`)
  })

  it('coverage tab: ticket routing, the enabled escalation levels and the dedications', async () => {
    const { wrapper, hrefs } = await mountAt('machines', `/dashboard/machines/${ACTIVE}?tab=coverage`)
    expect(wrapper.text()).toContain('Screwy McTorque')
    expect(hrefs()).toEqual(expect.arrayContaining(['/dashboard/users/usr-31', '/dashboard/personnel-groups/grp-1', '/dashboard/users/usr-9', '/dashboard/escalations/matrix']))
    const ladder = wrapper.find('[data-testid="machine-escalation-ladder"]')
    expect(ladder.findAll('li')).toHaveLength(1)
    expect(ladder.text()).toContain('after 30 min')
    expect(wrapper.find('[data-dedicationspanel]').exists()).toBe(true)
    const preview = fetchMock.mock.calls.find(([url]) => String(url).includes('matrix/preview'))!
    expect(preview[1].body).toMatchObject({ stationId: ACTIVE, priority: 'High' })
  })

  it('lifecycle tab: the service journal as a timeline linking to the ticket, and the decommission form', async () => {
    const { wrapper, hrefs } = await mountAt('machines', `/dashboard/machines/${ACTIVE}?tab=lifecycle`)
    expect(wrapper.find('[data-timeline]').text()).toContain('Machine-raised incident ticket created')
    expect(hrefs()).toContain('/dashboard/tickets/t-1')
    expect(wrapper.find('[data-lifecyclepanel]').exists()).toBe(true)
  })

  it('a decommissioned station keeps its page, says so, and offers no status change', async () => {
    const { wrapper } = await mountAt('machines', `/dashboard/machines/${RETIRED}?tab=lifecycle`)
    expect(wrapper.find('[data-testid="machine-status"]').text()).toBe('Decommissioned')
    expect(wrapper.find('[data-testid="machine-retired"]').text()).toContain('End of life')
    expect(wrapper.find('[data-testid="machine-toggle-maintenance"]').exists()).toBe(false)
    expect(wrapper.find('[data-lifecyclepanel]').exists()).toBe(false)
    // Bringing it back needs EndpointConfigManagement (security review r9 B-2): the system administrator may.
    await wrapper.find('[data-testid="machine-return-to-service"]').trigger('click')
    await flushPromises()
    const call = fetchMock.mock.calls.find(([url, opts]) => String(url).endsWith(`/api/v1/machine/${RETIRED}/status`) && opts?.method === 'PUT')!
    expect(call[1].body).toEqual({ status: 'active' })
  })

  it('a technician toggles maintenance; "Set inactive" and "Return to service" are locked with the roles that may', async () => {
    const { useAuthSession } = await import('~/composables/useAuthSession')
    const session = useAuthSession() as any
    session.userRole.value = 'technician'
    session.canManageEndpoints.value = false
    try {
      const { wrapper } = await mountAt('machines', `/dashboard/machines/${ACTIVE}`)
      expect(wrapper.find('[data-testid="machine-toggle-maintenance"]').attributes('disabled')).toBeUndefined()
      expect(wrapper.find('[data-testid="machine-set-inactive"]').attributes('disabled')).toBeDefined()
      const retired = await mountAt('machines', `/dashboard/machines/${RETIRED}`)
      expect(retired.wrapper.find('[data-testid="machine-return-to-service"]').attributes('disabled')).toBeDefined()
    } finally {
      session.userRole.value = 'system_admin'
      session.canManageEndpoints.value = true
    }
  })

  it('"Set to maintenance" patches the status and reloads', async () => {
    const { wrapper } = await mountAt('machines', `/dashboard/machines/${ACTIVE}`)
    await wrapper.find('[data-testid="machine-toggle-maintenance"]').trigger('click')
    await flushPromises()
    const call = fetchMock.mock.calls.find(([url, opts]) => String(url).endsWith(`/api/v1/machine/${ACTIVE}/status`) && opts?.method === 'PUT')!
    expect(call[1].body).toEqual({ status: 'maintenance' })
  })

  it('a shared station (no organisation) is read-only for an organisation user: no status change, no decommission form', async () => {
    const { useAuthSession } = await import('~/composables/useAuthSession')
    const session = useAuthSession() as any
    session.userRole.value = 'engineer'
    try {
      const shared = { ...machines[0], id: 'shared-1', customIdentifier: 'LINE-G-OP010', organizationId: null }
      machinesAnswer = async () => [shared]
      const { wrapper } = await mountAt('machines', '/dashboard/machines/shared-1?tab=lifecycle')
      expect(wrapper.find('[data-testid="machine-toggle-maintenance"]').attributes('disabled')).toBeDefined()
      expect(wrapper.find('[data-testid="machine-shared-read-only"]').text()).toContain('only platform administrators change it')
      expect(wrapper.find('[data-lifecyclepanel]').exists()).toBe(false)
    } finally {
      session.userRole.value = 'system_admin'
    }
  })

  it('an unknown reference is a not-found page that names it and links back to the list', async () => {
    const { wrapper } = await mountAt('machines', '/dashboard/machines/OP-999')
    expect(wrapper.find('[data-page-state="not-found"]').text()).toContain('OP-999')
    expect(wrapper.find('[data-testid="page-state-back"]').attributes('href')).toBe('/dashboard/machines')
    expect(wrapper.find('[data-testid="machine-title"]').exists()).toBe(false)
  })

  it('a refused directory is a no-access page, a failed load can be retried', async () => {
    machinesAnswer = () => Promise.reject(Object.assign(new Error('Forbidden'), { statusCode: 403 }))
    const denied = await mountAt('machines', `/dashboard/machines/${ACTIVE}`)
    expect(denied.wrapper.find('[data-page-state="forbidden"]').exists()).toBe(true)
    denied.wrapper.unmount()

    machinesAnswer = () => Promise.reject(Object.assign(new Error('Bad gateway'), { statusCode: 502 }))
    const failed = await mountAt('machines', `/dashboard/machines/${ACTIVE}`)
    expect(failed.wrapper.find('[data-page-state="error"]').exists()).toBe(true)
    machinesAnswer = () => Promise.resolve(machines)
    await failed.wrapper.find('[data-testid="page-state-retry"]').trigger('click')
    await flushPromises()
    expect(failed.wrapper.find('[data-testid="machine-title"]').exists()).toBe(true)
  })

  it('shows the detail skeleton until the directory answered', async () => {
    let resolve!: (v: any[]) => void
    machinesAnswer = () => new Promise<any[]>((r) => { resolve = r })
    const { wrapper } = await mountAt('machines', `/dashboard/machines/${ACTIVE}`)
    expect(wrapper.find('[data-skeleton="detail"]').exists()).toBe(true)
    expect(wrapper.find('[data-page-state]').exists()).toBe(false)
    resolve(machines)
    await flushPromises()
    expect(wrapper.find('[data-skeleton]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="machine-title"]').exists()).toBe(true)
  })
})

describe('controller page /dashboard/clients/<id>', () => {
  it('renders the controller: state, identity, resources and the stations it controls', { timeout: 30000 }, async () => {
    const { wrapper, hrefs } = await mountAt('clients', `/dashboard/clients/${CTRL}`)
    expect(wrapper.find('[data-testid="controller-title"]').text()).toBe('IPC-L01-MAIN')
    expect(wrapper.find('[data-testid="controller-state"]').text()).toBe('Online')
    const identity = wrapper.find('[data-testid="controller-identity"]').text()
    for (const fact of ['IPC-L01-MAIN', '192.168.101.12', '02:65:54:01:65:02', 'Windows 10 IoT', '101']) expect(identity).toContain(fact)
    const resources = wrapper.find('[data-testid="controller-resources"]').text()
    expect(resources).toContain('41.3')
    expect(resources).toContain('55.1')
    expect(resources).toContain('8.5 GB')
    expect(wrapper.find('[data-testid="controller-stations"]').text()).toContain('L01-OP100')
    expect(hrefs()).toEqual(expect.arrayContaining([`/dashboard/machines/${ACTIVE}`, '/dashboard/personnel-groups/team-1', '/dashboard/map?stationId=L01-OP010', '/dashboard/clients']))
    // What the agent reported and has no place of its own
    expect(wrapper.text()).toContain('C6030')
  })

  it('names the organisation, falls back to its id, and says when there is none (review ui-13)', async () => {
    const identity = async () => (await mountAt('clients', `/dashboard/clients/${CTRL}`)).wrapper.find('[data-testid="controller-identity"]').text()
    let text = await identity()
    expect(text).toContain('Line 01 Assembly')
    expect(text).not.toContain('org-line-01')
    // An organisation the caller cannot list keeps its id.
    controllersAnswer = () => Promise.resolve([{ ...controllersRaw[0], organizationId: 'org-elsewhere' }])
    expect(await identity()).toContain('org-elsewhere')
    for (const organizationId of ['Heimdall Root', null]) {
      controllersAnswer = () => Promise.resolve([{ ...controllersRaw[0], organizationId }])
      text = await identity()
      expect(text).toContain('No organisation (visible to every organisation)')
      expect(text).not.toContain('Heimdall Root')
    }
  })

  it('resolves a hostname (any case) as well as the id', async () => {
    const { wrapper } = await mountAt('clients', '/dashboard/clients/ipc-spare')
    expect(wrapper.find('[data-testid="controller-title"]').text()).toBe('IPC-SPARE')
    expect(wrapper.find('[data-testid="controller-state"]').text()).toBe('Offline')
  })

  it('tabs live in the URL: agent timeline, software, commands and events', async () => {
    const { wrapper, router } = await mountAt('clients', `/dashboard/clients/${CTRL}?tab=agent`)
    expect(wrapper.find('[data-lifecycletimeline]').exists()).toBe(true)
    expect(wrapper.find('[data-crashreports]').exists()).toBe(true)

    await wrapper.find('[data-testid="tab-software"]').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query).toEqual({ tab: 'software' })
    expect(wrapper.text()).toContain('Real-Time Metrics')
    expect(wrapper.text()).toContain('TwinCAT')

    await wrapper.find('[data-testid="tab-commands"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-timeline]').text()).toContain('Agent started')
    expect(fetchMock.mock.calls.some(([url]) => String(url) === `/api/v1/ClientPc/${CTRL}/agent-events`)).toBe(true)
  })

  it('the header actions open the command and remote-view dialogs for this controller', async () => {
    const { wrapper } = await mountAt('clients', `/dashboard/clients/${CTRL}`)
    const modal = (name: string) => wrapper.findComponent({ name })
    expect(modal('CommandModal').props('open')).toBe(false)
    await wrapper.find('[data-testid="controller-command"]').trigger('click')
    expect(modal('CommandModal').props()).toMatchObject({ open: true, controller: { id: CTRL } })
    await wrapper.find('[data-testid="controller-remote"]').trigger('click')
    expect(modal('RemoteModal').props('open')).toBe(true)
  })

  it('a hostname several client PCs carry offers them to choose from and opens none (review ui-14)', async () => {
    const OLD = '7e1d0c2b-0000-4000-8000-000000000001'
    const twin = { ...controllersRaw[0], id: OLD, macAddress: '02:65:54:01:65:99', machineIdentifier: 'mid-old', lastOnline: '2026-01-01T00:00:00Z' }
    controllersAnswer = () => Promise.resolve([controllersRaw[0], controllersRaw[1], twin])
    const { wrapper, hrefs } = await mountAt('clients', '/dashboard/clients/ipc-l01-main?tab=agent')
    expect(wrapper.find('[data-testid="controller-title"]').exists()).toBe(false)
    const chooser = wrapper.get('[data-testid="controller-chooser"]')
    expect(chooser.text()).toContain('Several client PCs are named "ipc-l01-main"')
    expect(chooser.text()).toContain('02:65:54:01:65:99')
    expect(hrefs()).toEqual(expect.arrayContaining([`/dashboard/clients/${OLD}?tab=agent`, `/dashboard/clients/${CTRL}?tab=agent`]))
    // Nothing is loaded for either PC while the user has not chosen.
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes('/agent-events'))).toBe(false)
    // The id opens the PC itself.
    const byId = await mountAt('clients', `/dashboard/clients/${OLD}`)
    expect(byId.wrapper.find('[data-testid="controller-title"]').text()).toBe('IPC-L01-MAIN')
    expect(byId.wrapper.find('[data-testid="controller-identity"]').text()).toContain('02:65:54:01:65:99')
  })

  it('an unknown reference is a not-found page that links back to the list', async () => {
    const { wrapper } = await mountAt('clients', '/dashboard/clients/IPC-GONE')
    expect(wrapper.find('[data-page-state="not-found"]').text()).toContain('IPC-GONE')
    expect(wrapper.find('[data-testid="page-state-back"]').attributes('href')).toBe('/dashboard/clients')
  })

  it('a failed fleet load is an error page, not "not found"', async () => {
    controllersAnswer = () => Promise.reject(Object.assign(new Error('Bad gateway'), { statusCode: 502 }))
    const { wrapper } = await mountAt('clients', `/dashboard/clients/${CTRL}`)
    expect(wrapper.find('[data-page-state="error"]').exists()).toBe(true)
    expect(wrapper.find('[data-page-state="not-found"]').exists()).toBe(false)
  })
})
