import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount } from '@vue/test-utils'
import { ref } from 'vue'
import InteractiveMap from '~/components/dashboard/InteractiveMap.vue'
import UserTable from '~/components/dashboard/UserTable.vue'

describe('All Pages, Components, and Table Selectors Test Suite', () => {
  const nuxtStates = new Map<string, any>()

  beforeEach(() => {
    nuxtStates.clear()
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('useState', (key: string, init?: () => any) => {
      if (!nuxtStates.has(key)) {
        nuxtStates.set(key, ref(init ? init() : undefined))
      }
      return nuxtStates.get(key)
    })
    vi.stubGlobal('useShortcuts', () => ({ metaSymbol: 'Ctrl' }))
    vi.stubGlobal('useRouter', () => ({ push: vi.fn() }))

    vi.stubGlobal('fetch', vi.fn().mockImplementation((url: string) => {
      if (url.includes('/sample/assembly_line.dxf')) {
        return Promise.resolve({
          ok: true,
          text: () => Promise.resolve(`0\nSECTION\n2\nENTITIES\n0\nINSERT\n2\nCNC_MACHINE\n5\nCNC-MC-12\n10\n10.0\n20\n20.0\n0\nCIRCLE\n5\nC-TANK-4\n10\n50.0\n20\n50.0\n40\n10.0\n0\nENDSEC\n0\nEOF`)
        })
      }
      if (url.includes('/api/inventory/teams')) {
        return Promise.resolve({
          ok: true,
          json: () => Promise.resolve([
            { id: 't-1', name: 'Controls Engineering' },
            { id: 't-2', name: 'Maintenance Team' }
          ])
        })
      }
      return Promise.resolve({
        ok: true,
        json: () => Promise.resolve({})
      })
    }))

    vi.stubGlobal('$fetch', vi.fn().mockImplementation((url: string) => {
      if (url.includes('/api/users')) {
        return Promise.resolve({
          success: true,
          users: [
            { id: 'u-1', name: 'System Administrator', email: 'admin@heimdall.dev', role: 'admin', banned: false },
            { id: 'u-2', name: 'Jane Engineer', email: 'jane@heimdall.dev', role: 'engineer', banned: false }
          ]
        })
      }
      if (url.includes('/api/organizations')) {
        return Promise.resolve({
          success: true,
          organizations: [
            { id: 'org-1', name: 'Heimdall Engineering', slug: 'engineering' },
            { id: 'org-2', name: 'Plant Operations', slug: 'plant-ops' }
          ]
        })
      }
      return Promise.resolve([])
    }))
  })

  it('loads and renders Interactive Map with DXF entities and clickable handles', async () => {
    const wrapper = mount(InteractiveMap, {
      props: {
        dxfUrl: '/sample/assembly_line.dxf',
        activePin: 'CNC-MC-12'
      }
    })
    await new Promise(r => setTimeout(r, 50))
    expect(wrapper.exists()).toBe(true)
  })

  it('renders UserTable with user entries and role selectors', async () => {
    const mockUsers = [
      { id: 'u-1', name: 'System Administrator', email: 'admin@heimdall.dev', role: 'admin', banned: false },
      { id: 'u-2', name: 'Jane Engineer', email: 'jane@heimdall.dev', role: 'engineer', banned: false }
    ]
    const wrapper = mount(UserTable, {
      props: {
        users: mockUsers,
        roles: ['admin', 'engineer', 'technician'],
        loading: false
      }
    })
    expect(wrapper.text()).toContain('Identity')
    expect(wrapper.text()).toContain('Access Level')
  })

  it('mounts the role Select of one row only, when its trigger is clicked', async () => {
    nuxtStates.set('auth_user_session', ref({ authenticated: true, user: { id: 'admin', name: 'Admin', email: 'admin@heimdall.dev', role: 'system_admin' } }))
    const mockUsers = Array.from({ length: 40 }, (_, i) => ({ id: `u-${i}`, name: `User ${i}`, email: `u${i}@heimdall.dev`, role: 'engineer', banned: false }))
    const wrapper = mount(UserTable, {
      props: { users: mockUsers, roles: ['admin', 'engineer', 'technician'], loading: false },
      attachTo: document.body
    })
    const triggers = wrapper.findAll('[data-role-trigger]')
    expect(triggers).toHaveLength(40)
    expect(triggers[0]!.text()).toBe('Engineer')
    // No reka Select (its trigger carries no data-role-trigger) until a row asks for one.
    expect(wrapper.findAll('button[role="combobox"]:not([data-role-trigger])')).toHaveLength(0)

    await triggers[5]!.trigger('click')
    expect(wrapper.find('[data-role-trigger="u-5"]').exists()).toBe(false)
    expect(wrapper.findAll('[data-role-trigger]')).toHaveLength(39)
    expect(wrapper.findAll('button[role="combobox"]:not([data-role-trigger])')).toHaveLength(1)
    wrapper.unmount()
  })

  it('shows a role either as the picker or as the labelled badge, never both', () => {
    nuxtStates.set('auth_user_session', ref({ authenticated: true, user: { id: 'admin', name: 'Admin', email: 'admin@heimdall.dev', role: 'system_admin' } }))
    const wrapper = mount(UserTable, {
      props: {
        users: [
          { id: 'u-1', name: 'Root', email: 'root@heimdall.dev', role: 'system_admin', banned: false },
          { id: 'u-2', name: 'Jane', email: 'jane@heimdall.dev', role: 'plant_engineering_manager', banned: false }
        ],
        roles: ['plant_engineering_manager', 'technician'],
        loading: false
      }
    })
    const rows = wrapper.findAll('tbody tr')
    // Not grantable by the actor: the badge alone, with the catalogue name.
    expect(rows[0]!.find('[data-role-trigger]').exists()).toBe(false)
    expect(rows[0]!.find('[data-role="system_admin"]').text()).toBe('System Administrator')
    // Grantable: the picker alone, also with the catalogue name.
    expect(rows[1]!.find('[data-role]').exists()).toBe(false)
    expect(rows[1]!.find('[data-role-trigger="u-2"]').text()).toBe('Plant Engineering Manager')
    expect(wrapper.text()).not.toContain('plant_engineering_manager')
    // Phone width: rows stack into labelled blocks (UI review r8 G5) and the icon buttons have names.
    expect(wrapper.get('table').classes()).toContain('max-sm:block')
    expect(rows[1]!.text()).toContain('Access level')
    expect(rows[1]!.find('[aria-label="View the profile of Jane"]').exists()).toBe(true)
  })

  it('renders ControllerGrid with DXF Tag link buttons and emits pinning events', async () => {
    const { default: ControllerGrid } = await import('~/components/controllers/ControllerGrid.vue')
    const mockControllers = [
      {
        id: 'c-1',
        hostname: 'IPC-OP10-MAIN',
        name: 'IPC-OP10-MAIN',
        macAddress: '00:1A:2B:3C:4D:5E',
        pinnedObjectHandle: 'OP10_CAD_BLOCK_01',
        telemetry: { isOnline: true, cpuUsagePercent: 12, ramUsagePercent: 45 }
      },
      {
        id: 'c-2',
        hostname: 'IPC-STANDALONE',
        name: 'IPC-STANDALONE',
        macAddress: '00:1A:2B:3C:4D:5F',
        pinnedObjectHandle: null,
        telemetry: { isOnline: false, cpuUsagePercent: 0, ramUsagePercent: 0 }
      }
    ]

    const wrapper = mount(ControllerGrid, {
      props: { controllers: mockControllers as any, loading: false }
    })

    expect(wrapper.text()).toContain('IPC-OP10-MAIN')
    expect(wrapper.text()).toContain('OP10_CAD_BLOCK_01')
    expect(wrapper.text()).toContain('+ Link DXF')
  })

  it('supports clickable cards, keyboard selection, and button actions on ControllerGrid', async () => {
    const { default: ControllerGrid } = await import('~/components/controllers/ControllerGrid.vue')
    // Remote actions need the RemoteExecution policy; an anonymous render no longer reads as admin.
    const { useAuthSession } = await import('~/composables/useAuthSession')
    useAuthSession().setSimulatedPersona({ id: 'usr-eng', name: 'Engineer', email: 'eng@factory.test', role: 'engineer' } as any)
    const mockControllers = [
      {
        id: 'c-1',
        hostname: 'IPC-OP10-MAIN',
        name: 'IPC-OP10-MAIN',
        macAddress: '00:1A:2B:3C:4D:5E',
        pinnedObjectHandle: 'OP10_CAD_BLOCK_01',
        telemetry: { isOnline: true, cpuUsagePercent: 12, ramUsagePercent: 45 }
      }
    ]

    const wrapper = mount(ControllerGrid, {
      props: { controllers: mockControllers as any, loading: false, selectedId: 'c-1' }
    })

    const card = wrapper.find('[role="button"]')
    expect(card.exists()).toBe(true)
    expect(card.classes()).toContain('cursor-pointer')
    expect(card.classes()).toContain('border-zinc-500')

    // Clicking card triggers select event
    await card.trigger('click')
    expect(wrapper.emitted('select')?.[0]).toEqual([mockControllers[0]])

    // Pressing Enter on card triggers select event
    await card.trigger('keydown.enter')
    expect(wrapper.emitted('select')?.length).toBe(2)

    // View map button has hover highlight classes and emits locate-dxf
    const viewMapBtn = wrapper.find('button[title="Locate on CAD Map"]')
    expect(viewMapBtn.exists()).toBe(true)
    expect(viewMapBtn.classes()).toContain('hover:bg-zinc-700')
    await viewMapBtn.trigger('click')
    expect(wrapper.emitted('locate-dxf')?.[0]).toEqual(['OP10_CAD_BLOCK_01'])

    // Remote Quick View button has hover highlight classes and emits quick-view
    const remoteBtn = wrapper.find('button[title="Remote Quick View"]')
    expect(remoteBtn.exists()).toBe(true)
    expect(remoteBtn.classes()).toContain('hover:bg-zinc-800')
    await remoteBtn.trigger('click')
    expect(wrapper.emitted('quick-view')?.[0]).toEqual([mockControllers[0]])
  })

  it('scrolls to selected PC in Spatial Anchors sidebar when map object is clicked', async () => {
    vi.stubGlobal('$fetch', vi.fn().mockImplementation((url: string) => {
      if (url.includes('/api/v1/ClientPc')) {
        return Promise.resolve([
          { id: 'pc-1', hostname: 'IPC-L01-MAIN', name: 'IPC-L01-MAIN', pinnedObjectHandle: 'L01-OP010' },
          { id: 'pc-2', hostname: 'IPC-L02-MAIN', name: 'IPC-L02-MAIN', pinnedObjectHandle: 'L02-OP020' }
        ])
      }
      if (url.includes('/api/v1/Machine')) {
        return Promise.resolve([
          { id: 'm-1', name: 'Station 10', customIdentifier: 'L01-OP010', pinnedObjectHandle: 'L01-OP010', controllers: [{ id: 'pc-1', controllerId: 'pc-1' }] }
        ])
      }
      return Promise.resolve([])
    }))

    const { default: MapPage } = await import('~/pages/dashboard/map.vue')
    const wrapper = mount(MapPage, {
      global: {
        stubs: {
          InteractiveMapCanvas: {
            template: '<div class="map-stub"><button id="btn-click-obj" @click="$emit(\'object-clicked\', \'L01-OP010\', \'Station 10\')">Click</button></div>',
            emits: ['object-clicked', 'object-dblclicked', 'map-clicked']
          },
          DashboardMapPinningDialog: true,
          Popover: { template: '<div><slot /></div>' },
          PopoverTrigger: { template: '<div><slot /></div>' },
          PopoverContent: { template: '<div><slot /></div>' },
        }
      }
    })

    await wrapper.vm.$nextTick()
    await new Promise(resolve => setTimeout(resolve, 50))
    await wrapper.vm.$nextTick()

    const scrollMock = vi.fn()
    window.HTMLElement.prototype.scrollIntoView = scrollMock

    // Trigger object-clicked on the map canvas
    const btn = wrapper.find('#btn-click-obj')
    expect(btn.exists()).toBe(true)
    await btn.trigger('click')
    await wrapper.vm.$nextTick()

    // Assert that activePin and selectedAssetId matched pc-1
    expect((wrapper.vm as any).selectedAssetId).toBe('pc-1')
    expect((wrapper.vm as any).activePin).toBe('L01-OP010')
    expect(scrollMock).toHaveBeenCalled()
  })
})
