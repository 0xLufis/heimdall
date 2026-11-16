import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'

// The page is tested for what it does with the URL; its children are replaced by probes.
vi.mock('../../../src/frontend/web/app/components/machines/MachineTable.vue', () => ({
  default: defineComponent({
    name: 'MachineTable',
    props: ['machines'],
    emits: ['quick-view', 'context-menu'],
    setup: (props) => () => h('ul', { 'data-table': '' }, (props.machines || []).map((m: any) => h('li', { 'data-machine': m.id }, m.name)))
  })
}))
vi.mock('../../../src/frontend/web/app/components/machines/MachineCardGrid.vue', () => ({
  default: defineComponent({
    name: 'MachineCardGrid',
    props: ['machines', 'loading'],
    emits: ['open', 'open3d', 'openTree', 'openQuickView', 'openDecommission', 'contextMenu'],
    setup: (props) => () => h('ul', { 'data-grid': '' }, (props.machines || []).map((m: any) => h('li', { 'data-machine': m.id }, m.name)))
  })
}))
vi.mock('../../../src/frontend/web/app/components/machines/StationDetailWorkbench.vue', () => ({
  default: defineComponent({
    name: 'StationDetailWorkbench',
    props: ['open', 'machine', 'initialTab'],
    emits: ['update:open', 'refresh'],
    setup: (props) => () => h('aside', { 'data-workbench': String(props.open), 'data-tab': props.initialTab, 'data-station': props.machine?.id || '', 'data-station-name': props.machine?.name || '' })
  })
}))
vi.mock('../../../src/frontend/web/app/components/machines/MachineLineHierarchy.vue', () => ({ default: defineComponent({ render: () => h('div') }) }))
vi.mock('../../../src/frontend/web/app/components/inventory/StationPhysicalView.vue', () => ({ default: defineComponent({ render: () => h('div') }) }))
vi.mock('../../../src/frontend/web/app/components/machines/MachineToolbar.vue', () => ({
  default: defineComponent({
    name: 'MachineToolbar',
    props: ['searchQuery', 'activeView', 'statusFilter', 'totalCount'],
    emits: ['update:searchQuery', 'update:activeView', 'update:statusFilter', 'reset'],
    setup: (props) => () => h('div', { 'data-toolbar': '', 'data-search': props.searchQuery, 'data-status': props.statusFilter, 'data-count': String(props.totalCount) })
  })
}))

const ACTIVE = '008ed0dd-9223-54b8-a191-8d76b5af4f3f'
const RETIRED = '52975097-411e-5e6a-b710-b6c64bb90800'
const machines = [
  { id: ACTIVE, name: 'L01-OP100', displayName: 'Cover Fastener', customIdentifier: 'LINE-01-OP100', pinnedObjectHandle: 'L01-OP100', status: 'active', machineType: 'FasteningStation', controllers: [] },
  { id: 'm-2', name: 'L01-OP010', displayName: 'Loader', customIdentifier: 'LINE-01-OP010', status: 'active', machineType: 'Loader', controllers: [] },
  { id: RETIRED, name: 'L03-OP050', displayName: 'Vision Cell', customIdentifier: 'LINE-03-OP050', status: 'decommissioned', machineType: 'Vision', controllers: [] }
]

let resolveMachines: ((value: any[]) => void) | null = null

const mountPage = async (start: string, { deferred = false } = {}) => {
  resolveMachines = null
  vi.stubGlobal('$fetch', vi.fn((url: string) => {
    if (url === '/api/machines') {
      return deferred ? new Promise<any[]>((resolve) => { resolveMachines = resolve }) : Promise.resolve(machines)
    }
    return Promise.resolve([])
  }))
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push(start)
  await router.isReady()
  const Page = (await import('../../../src/frontend/web/app/pages/dashboard/machines/index.vue')).default
  const wrapper = mount(Page, { global: { plugins: [router], stubs: { Button: { template: '<button><slot /></button>' } } } })
  await flushPromises()
  const shown = () => wrapper.findAll('[data-machine]').map(li => li.attributes('data-machine'))
  const workbench = () => wrapper.find('[data-workbench]').attributes()
  return { wrapper, router, shown, workbench }
}

describe('/dashboard/machines (page): directory, views and old deep links', () => {
  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('useState', (_key: string, init?: () => any) => ref(init ? init() : undefined))
    vi.stubGlobal('useRuntimeConfig', () => ({ public: {} }))
  })

  it('shows the active floor as a table by default; ?view=machines switches to the cards', { timeout: 30000 }, async () => {
    const { wrapper, shown, router } = await mountPage('/dashboard/machines')
    expect(wrapper.find('[data-table]').exists()).toBe(true)
    expect(wrapper.find('[data-grid]').exists()).toBe(false)
    expect(shown()).toEqual([ACTIVE, 'm-2'])

    await router.push('/dashboard/machines?view=machines')
    await flushPromises()
    expect(wrapper.find('[data-grid]').exists()).toBe(true)
    expect(wrapper.find('[data-table]').exists()).toBe(false)
  })

  it('?search= filters the directory', async () => {
    const { wrapper, shown } = await mountPage('/dashboard/machines?search=loader')
    expect(wrapper.find('[data-toolbar]').attributes('data-search')).toBe('loader')
    expect(shown()).toEqual(['m-2'])
  })

  it('?id=<uuid> redirects to the station\'s page', async () => {
    const { router } = await mountPage(`/dashboard/machines?id=${ACTIVE}`)
    expect(router.currentRoute.value.fullPath).toBe(`/dashboard/machines/${ACTIVE}`)
  })

  it('?search=&tree= redirects to the station\'s page before the list is loaded', async () => {
    const { router } = await mountPage(`/dashboard/machines?search=L01-OP100&tree=${ACTIVE}`, { deferred: true })
    expect(router.currentRoute.value.fullPath).toBe(`/dashboard/machines/${ACTIVE}`)
  })

  it('?decommission=<identifier> redirects to the lifecycle tab of the station\'s page', async () => {
    const { router } = await mountPage('/dashboard/machines?decommission=LINE-01-OP100')
    expect(router.currentRoute.value.path).toBe('/dashboard/machines/LINE-01-OP100')
    expect(router.currentRoute.value.query).toEqual({ tab: 'lifecycle' })
  })

  it('an old link that arrives on the open page is redirected too', async () => {
    const { router } = await mountPage('/dashboard/machines')
    await router.push(`/dashboard/machines?decommission=${RETIRED}`)
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe(`/dashboard/machines/${RETIRED}?tab=lifecycle`)
  })

  it('a card opens the station\'s page; the quick view opens from a row and never from the URL', async () => {
    const { wrapper, router, workbench } = await mountPage('/dashboard/machines?view=machines')
    expect(workbench()['data-workbench']).toBe('false')
    wrapper.findComponent({ name: 'MachineCardGrid' }).vm.$emit('open', machines[0])
    await flushPromises()
    expect(router.currentRoute.value.path).toBe(`/dashboard/machines/${ACTIVE}`)

    await router.push('/dashboard/machines')
    await flushPromises()
    wrapper.findComponent({ name: 'MachineTable' }).vm.$emit('quick-view', machines[1])
    await flushPromises()
    expect(workbench()).toMatchObject({ 'data-workbench': 'true', 'data-station': 'm-2' })
    expect(router.currentRoute.value.fullPath).toBe('/dashboard/machines')
  })
})
