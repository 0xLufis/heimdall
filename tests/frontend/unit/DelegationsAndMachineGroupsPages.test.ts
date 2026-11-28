import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount } from '@vue/test-utils'
import DelegationsManager from '../../../src/frontend/web/app/components/tickets/DelegationsManager.vue'
import MachineGroupManager from '../../../src/frontend/web/app/components/tickets/MachineGroupManager.vue'
import { navMenu } from '../../../src/frontend/web/app/constants/menus'

vi.stubGlobal('useAuthSession', () => ({
  user: { value: { id: 'usr-1', name: 'Plant Admin', email: 'admin@heimdall.dev' } },
  userRole: { value: 'system_admin' },
  dedicationTier: { value: 'manager' },
  simulatedPersona: { value: null },
  setSimulatedPersona: vi.fn(),
  clearSimulatedPersona: vi.fn()
}))

const mockGroups = [
  { id: 'grp-1', name: 'Battery Plant 01', description: 'Main plant floor', parentId: null, machineTypes: ['Milling', 'Fitting'] },
  { id: 'grp-2', name: 'Line 06 Module Assembly', description: 'Assembly line', parentId: 'grp-1', machineTypes: ['Screwing Station', 'AOI'] }
]

const mockRules = [
  { id: 'r-1', scopeType: 'Technology', target: 'Milling', technicianName: 'István Kovács', role: 'Manager' }
]

describe('Frontend Reorganization: Delegations and Machine Groups', () => {
  beforeEach(() => {
    vi.stubGlobal('$fetch', vi.fn((url: string) => {
      if (url === '/api/machine-groups') return Promise.resolve(mockGroups)
      if (url === '/api/v1/Technician/rules') return Promise.resolve(mockRules)
      if (url === '/api/v1/Technician/absences') return Promise.resolve([])
      if (url === '/api/integrations/teams/ooo') return Promise.resolve([])
      if (url === '/api/v1/Technician/candidates') return Promise.resolve([
        { id: 'c-1', name: 'István Kovács', department: 'Maintenance', role: 'technician' }
      ])
      return Promise.resolve([])
    }))
  })

  it('organizes the sidebar into task-oriented sections', () => {
    const headings = navMenu.map(g => g.heading)
    expect(headings).toEqual(['Overview', 'Maintenance', 'Assets', 'Monitoring', 'Automation & Configuration', 'People & Access', 'Administration'])

    const links = (heading: string) => navMenu.find(g => g.heading === heading)!.items.map((i: any) => i.link)

    expect(links('Overview')).toEqual(['/dashboard', '/dashboard/map'])
    expect(links('Maintenance')).toEqual(['/dashboard/tickets', '/dashboard/escalations', '/dashboard/tasks', '/dashboard/tickets/templates', '/dashboard/delegations', '/dashboard/personnel-groups', '/dashboard/dedications'])
    expect(links('Assets')).toEqual(['/dashboard/machines', '/dashboard/machine-groups', '/dashboard/clients', '/dashboard/inventory', '/dashboard/inventory/suppliers'])
    expect(links('Monitoring')).toEqual(['/dashboard/telemetry', '/dashboard/analytics'])
    expect(links('Automation & Configuration')).toEqual(['/dashboard/scripts', '/dashboard/templates', '/dashboard/plugins', '/dashboard/integrations', '/dashboard/telemetry/templates', '/dashboard/telemetry/configure'])
    expect(links('People & Access')).toEqual(['/dashboard/users', '/dashboard/organizations', '/dashboard/security-groups'])
    expect(links('Administration')).toEqual(['/dashboard/admin/pki', '/dashboard/admin/system-settings', '/admin/studio'])
  })

  it('shows only real technicians and no invented scope targets when the lists are empty or fail', async () => {
    vi.stubGlobal('$fetch', vi.fn((url: string) => {
      if (url === '/api/v1/Technician/candidates') return Promise.resolve([])
      if (url === '/api/machine-groups' || url === '/api/v1/Machine') return Promise.reject(new Error('502'))
      return Promise.resolve([])
    }))
    const queryFns: Array<(q: string) => Promise<unknown[]>> = []
    const wrapper = mount(DelegationsManager, {
      props: { isModal: false },
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' },
          SearchableTargetCombobox: {
            props: ['queryFn'],
            setup(props: any) { if (props.queryFn) queryFns.push(props.queryFn) },
            template: '<div></div>'
          }
        }
      }
    })
    await new Promise(r => setTimeout(r, 10))
    // The invented technician roster (István Kovács, Engineer Sally, ...) is gone.
    expect(wrapper.find('[data-testid="technicians-empty"]').exists()).toBe(true)
    for (const name of ['Engineer Sally', 'Engineer Orwell', 'Shift Leader Ferenc', 'Gábor Varga']) {
      expect(wrapper.text()).not.toContain(name)
    }
    // Scope target suggestions: none when groups / stations cannot be loaded.
    const vm = wrapper.vm as any
    const query = vm.queryScopeTargets ?? queryFns[0]
    expect(typeof query).toBe('function')
    vm.ruleForm.scopeType = 'Line/Group'
    expect(await query('')).toEqual([])
    vm.ruleForm.scopeType = 'Machine'
    expect(await query('')).toEqual([])
  })

  it('renders DelegationsManager with shift attendance, rules, and cluster tabs in full-page mode', async () => {
    const wrapper = mount(DelegationsManager, {
      props: { isModal: false },
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' },
          SearchableTargetCombobox: { template: '<div></div>' }
        }
      }
    })

    // Skeleton stats and tab body until the first load settles, then the real view.
    expect(wrapper.find('[data-testid="delegations-skeleton"]').exists()).toBe(true)
    await new Promise(r => setTimeout(r, 10))
    expect(wrapper.find('[data-testid="delegations-skeleton"]').exists()).toBe(false)

    // Assert top stats render in page mode
    expect(wrapper.text()).toContain('Total Technicians')
    expect(wrapper.text()).toContain('Available On Duty')
    expect(wrapper.text()).toContain('Absences Marked')
    expect(wrapper.text()).toContain('Teams OOO Status')

    // Assert tab buttons
    expect(wrapper.text()).toContain('Shift Attendance')
    expect(wrapper.text()).toContain('Technician Dedication')
    expect(wrapper.text()).toContain('Machine Group Clusters')
  })

  it('shows an absence end date sent as a timestamp as a date, not "Invalid Date"', async () => {
    vi.stubGlobal('$fetch', vi.fn((url: string) => {
      if (url.includes('absences')) return Promise.resolve([
        { id: 'a-1', technicianName: 'Otto Ohm', reason: 'Training', startDate: '2026-11-20T00:00:00Z', endDate: '2099-11-28T00:00:00Z' },
        { id: 'a-2', technicianName: 'Paul Pascal', reason: 'Vacation', startDate: '2026-11-20', endDate: '2099-12-02' }
      ])
      return Promise.resolve([])
    }))
    const wrapper = mount(DelegationsManager, {
      props: { isModal: false },
      global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, SearchableTargetCombobox: { template: '<div></div>' } } }
    })
    await new Promise(r => setTimeout(r, 10))
    expect(wrapper.text()).toContain('Training (until 2099-11-28)')
    expect(wrapper.text()).toContain('Vacation (until 2099-12-02)')
    expect(wrapper.text()).not.toContain('Invalid Date')
  })

  it('renders MachineGroupManager with hierarchy and cluster tags', async () => {
    const wrapper = mount(MachineGroupManager, {
      props: { isModal: false },
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' }
        }
      }
    })

    await new Promise(r => setTimeout(r, 10))

    // Assert page stats bar
    expect(wrapper.text()).toContain('Total Groups')
    expect(wrapper.text()).toContain('Root Plants')
    expect(wrapper.text()).toContain('Sub-Lines & Cells')

    // Assert hierarchy and form buttons
    expect(wrapper.text()).toContain('Group Structure Hierarchy')
    expect(wrapper.text()).toContain('Add Root Group')
  })

  it('allows editing a machine group cluster in DelegationsManager clusters tab', async () => {
    const patchMock = vi.fn(() => Promise.resolve({ id: 'grp-1', name: 'Battery Plant 01 Updated' }))
    vi.stubGlobal('$fetch', vi.fn((url: string, opts?: any) => {
      if (url === '/api/machine-groups' && (!opts || opts.method === 'GET')) return Promise.resolve(mockGroups)
      if (url.startsWith('/api/machine-groups/') && opts?.method === 'PATCH') return patchMock()
      if (url === '/api/v1/Technician/rules') return Promise.resolve(mockRules)
      if (url === '/api/v1/Technician/absences') return Promise.resolve([])
      if (url === '/api/integrations/teams/ooo') return Promise.resolve([])
      if (url === '/api/v1/Technician/candidates') return Promise.resolve([])
      return Promise.resolve([])
    }))

    const wrapper = mount(DelegationsManager, {
      props: { isModal: false },
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' },
          SearchableTargetCombobox: { template: '<div></div>' }
        }
      }
    })

    await new Promise(r => setTimeout(r, 20))

    // Switch to clusters tab
    const clusterTabBtn = wrapper.findAll('button').find(b => b.text().includes('Machine Group Clusters'))
    expect(clusterTabBtn).toBeDefined()
    await clusterTabBtn!.trigger('click')

    // Expect groups to be rendered
    expect(wrapper.text()).toContain('Battery Plant 01')

    // Find the Edit button for the first group
    const editBtn = wrapper.findAll('button').find(b => b.text().trim() === 'Edit')
    expect(editBtn).toBeDefined()

    // Click Edit
    await editBtn!.trigger('click')

    // The edit form should now be visible
    expect(wrapper.text()).toContain('Cluster Name')
    expect(wrapper.text()).toContain('Save Changes')
    expect(wrapper.text()).toContain('Parent Cluster')

    // Cancel editing
    const cancelBtn = wrapper.findAll('button').find(b => b.text().trim() === 'Cancel')
    expect(cancelBtn).toBeDefined()
    await cancelBtn!.trigger('click')

    // Edit form should be closed
    expect(wrapper.text()).not.toContain('Save Changes')
  })

  it('supports calendar view in Shift Attendance tab', async () => {
    const wrapper = mount(DelegationsManager, {
      props: { isModal: false },
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' },
          SearchableTargetCombobox: { template: '<div></div>' },
          CalendarWidget: { template: '<div data-testid="calendar-widget">Calendar Widget Mock</div>' }
        }
      }
    })

    await new Promise(r => setTimeout(r, 20))

    // Switch to Calendar view
    const calendarToggleBtn = wrapper.findAll('button').find(b => b.text().includes('Calendar'))
    expect(calendarToggleBtn).toBeDefined()
    await calendarToggleBtn!.trigger('click')

    // Calendar view is rendered
    expect(wrapper.text()).toContain('Shift Attendance Calendar')
    expect(wrapper.text()).toContain('Roster for')
  })

  it('offers the fleet\'s machine types for clusters, not a fixed list', async () => {
    vi.stubGlobal('$fetch', vi.fn((url: string) => {
      if (url === '/api/machines') return Promise.resolve([{ id: 'm-1', machineType: 'Laser Marker' }, { id: 'm-2', machineType: 'Milling' }, { id: 'm-3' }])
      if (url === '/api/machine-groups') return Promise.resolve(mockGroups)
      if (url === '/api/v1/Technician/rules') return Promise.resolve(mockRules)
      return Promise.resolve([])
    }))
    const wrapper = mount(DelegationsManager, {
      props: { isModal: false },
      global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, SearchableTargetCombobox: { template: '<div></div>' } } }
    })
    await new Promise(r => setTimeout(r, 20))
    await wrapper.findAll('button').find(b => b.text().includes('Machine Group Clusters'))!.trigger('click')
    await wrapper.findAll('button').find(b => b.text().trim() === 'Edit')!.trigger('click')

    const typeButtons = wrapper.findAll('button').map(b => b.text().trim())
    // From the fleet and the groups; the old hard-coded list's types are gone unless the fleet has them.
    for (const t of ['Laser Marker', 'Milling', 'Fitting', 'Screwing Station', 'AOI']) expect(typeButtons).toContain(t)
    expect(typeButtons).not.toContain('Painting')
    expect(typeButtons).not.toContain('Tester Cell')
  })
})
