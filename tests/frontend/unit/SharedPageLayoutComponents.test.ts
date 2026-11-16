import { describe, it, expect, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import { h, nextTick } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import DataTable from '~/components/common/DataTable.vue'
import PropertyList from '~/components/common/PropertyList.vue'
import PageTabs from '~/components/common/PageTabs.vue'
import PageState from '~/components/common/PageState.vue'
import PageHeader from '~/components/common/PageHeader.vue'
import PageSection from '~/components/common/PageSection.vue'
import EntityLink from '~/components/common/EntityLink.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import Timeline from '~/components/common/Timeline.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import DetailLayout from '~/components/common/DetailLayout.vue'
import { compareValues, groupRows, sortRows } from '~/utils/dataTable'
import { buildBreadcrumbTrail } from '~/composables/usePageBreadcrumb'
import { activeNavLink, collectNavLinks } from '~/composables/useSidebarSections'
import { useTabQuery } from '~/composables/useTabQuery'
import { controllerOnline, controllerState, formatReading, operationalState, stationStatus, ticketIsOpen, ticketStatus } from '~/utils/stationStatus'
import { formatDate, formatDateTime } from '~/utils/dateFormat'
import { navMenu, navMenuBottom } from '~/constants/menus'

const NuxtLink = { props: ['to'], template: '<a :href="typeof to === \'string\' ? to : JSON.stringify(to)"><slot /></a>' }
const stubs = { NuxtLink }
const makeRouter = async (start = '/') => {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push(start)
  await router.isReady()
  return router
}

describe('utils/dataTable', () => {
  it('compares numbers numerically and text with numbers in it naturally', () => {
    expect([10, 9, 100].sort(compareValues)).toEqual([9, 10, 100])
    expect(['L10', 'L2', 'l1'].sort(compareValues)).toEqual(['l1', 'L2', 'L10'])
  })

  it('sorts a copy, keeps ties in order and puts rows without a value last in both directions', () => {
    const rows = [{ n: 'b', v: 2 }, { n: 'x', v: null }, { n: 'a', v: 2 }, { n: 'c', v: 1 }, { n: 'y', v: undefined }]
    const asc = sortRows(rows, { key: 'v', dir: 'asc' }, r => r.v).map(r => r.n)
    const desc = sortRows(rows, { key: 'v', dir: 'desc' }, r => r.v).map(r => r.n)
    expect(asc).toEqual(['c', 'b', 'a', 'x', 'y'])
    expect(desc).toEqual(['b', 'a', 'c', 'x', 'y'])
    expect(rows[0]!.n).toBe('b')
  })

  it('groups rows under their label, unlabelled rows last', () => {
    const groups = groupRows([{ l: 'Line 10', n: 1 }, { l: '', n: 2 }, { l: 'Line 2', n: 3 }, { l: 'Line 10', n: 4 }], r => r.l)
    expect(groups.map(g => [g.label, g.rows.map(r => r.n)])).toEqual([['Line 2', [3]], ['Line 10', [1, 4]], ['Unassigned', [2]]])
  })
})

describe('DataTable', () => {
  const columns = [
    { key: 'name', label: 'Station', sortable: true },
    { key: 'oee', label: 'OEE', sortable: true, align: 'right' as const },
    { key: 'line', label: 'Line', hideBelow: 'md' as const }
  ]
  const rows = [
    { id: 'a', name: 'OP20', oee: 71, line: 'L1' },
    { id: 'b', name: 'OP10', oee: 93, line: 'L2' },
    { id: 'c', name: 'OP30', oee: null, line: 'L1' }
  ]
  const order = (wrapper: ReturnType<typeof mount>) => wrapper.findAll('tr[data-row-key]').map(tr => tr.attributes('data-row-key'))

  it('renders a captioned table whose primary cell links to the row page', async () => {
    const router = await makeRouter()
    const wrapper = mount(DataTable, { props: { columns, rows, caption: 'Stations', rowTo: (r: any) => `/dashboard/machines/${r.id}` }, global: { plugins: [router], stubs } })
    expect(wrapper.find('caption').text()).toBe('Stations')
    expect(wrapper.findAll('th[scope="col"]').map(th => th.text())).toEqual(['Station', 'OEE', 'Line'])
    expect(wrapper.find('tr[data-row-key="a"] a').attributes('href')).toBe('/dashboard/machines/a')
    // Every cell names its column for the stacked layout below 640 px.
    expect(wrapper.find('tr[data-row-key="a"]').findAll('td').map(td => td.attributes('data-label'))).toEqual(['Station', 'OEE', 'Line'])
    expect(order(wrapper)).toEqual(['a', 'b', 'c'])
  })

  it('a click on the row follows its link, a click on a control inside it does not', async () => {
    const router = await makeRouter()
    const wrapper = mount(DataTable, {
      props: { columns, rows, rowTo: (r: any) => `/dashboard/machines/${r.id}` },
      slots: { 'cell-line': () => h('button', { type: 'button', 'data-probe': '' }, 'act') },
      global: { plugins: [router], stubs }
    })
    await wrapper.find('tr[data-row-key="b"] [data-probe]').trigger('click')
    await nextTick()
    expect(router.currentRoute.value.path).toBe('/')
    await wrapper.find('tr[data-row-key="b"] td:nth-child(2)').trigger('click')
    await new Promise(r => setTimeout(r, 0))
    expect(router.currentRoute.value.path).toBe('/dashboard/machines/b')
  })

  it('sort headers are buttons that cycle ascending, descending, off and say so in aria-sort', async () => {
    const router = await makeRouter()
    const wrapper = mount(DataTable, { props: { columns, rows, sort: null }, global: { plugins: [router], stubs } })
    expect(wrapper.find('[data-testid="sort-line"]').exists()).toBe(false)
    await wrapper.find('[data-testid="sort-oee"]').trigger('click')
    expect(wrapper.emitted('update:sort')![0]).toEqual([{ key: 'oee', dir: 'asc' }])

    await wrapper.setProps({ sort: { key: 'oee', dir: 'asc' } })
    expect(order(wrapper)).toEqual(['a', 'b', 'c'])
    expect(wrapper.findAll('th[scope="col"]')[1]!.attributes('aria-sort')).toBe('ascending')
    await wrapper.find('[data-testid="sort-oee"]').trigger('click')
    expect(wrapper.emitted('update:sort')![1]).toEqual([{ key: 'oee', dir: 'desc' }])

    await wrapper.setProps({ sort: { key: 'oee', dir: 'desc' } })
    expect(order(wrapper)).toEqual(['b', 'a', 'c'])
    await wrapper.find('[data-testid="sort-oee"]').trigger('click')
    expect(wrapper.emitted('update:sort')![2]).toEqual([null])
  })

  it('groups rows under heading rows and sorts inside each group', async () => {
    const router = await makeRouter()
    const wrapper = mount(DataTable, { props: { columns, rows, groupBy: (r: any) => r.line, sort: { key: 'name', dir: 'asc' } }, global: { plugins: [router], stubs } })
    expect(wrapper.findAll('[data-group-row]').map(tr => tr.text().replace(/\s+/g, ' '))).toEqual(['L1 2', 'L2 1'])
    expect(order(wrapper)).toEqual(['a', 'c', 'b'])
  })

  it('says so when there is nothing to show', async () => {
    const router = await makeRouter()
    const wrapper = mount(DataTable, { props: { columns, rows: [], empty: 'No station matches.' }, global: { plugins: [router], stubs } })
    expect(wrapper.text()).toContain('No station matches.')
  })
})

describe('PropertyList', () => {
  it('renders a definition list: links, monospace values, a dash for a missing value', () => {
    const wrapper = mount(PropertyList, {
      props: { items: [
        { key: 'line', label: 'Line', value: 'Line 01', to: '/dashboard/machine-groups/g1' },
        { key: 'mac', label: 'MAC', value: '02:65', mono: true },
        { key: 'owner', label: 'Owner', value: '' },
        { key: 'gone', label: 'Hidden', value: 'x', hidden: true }
      ] },
      global: { stubs }
    })
    expect(wrapper.element.tagName).toBe('DL')
    expect(wrapper.findAll('dt').map(dt => dt.text())).toEqual(['Line', 'MAC', 'Owner'])
    expect(wrapper.find('dd a').attributes('href')).toBe('/dashboard/machine-groups/g1')
    expect(wrapper.findAll('dd')[1]!.classes()).toContain('font-mono')
    expect(wrapper.findAll('dd')[2]!.text()).toBe('—')
  })

  it('hideEmpty drops items without a value; a value slot replaces the default rendering', () => {
    const wrapper = mount(PropertyList, {
      props: { hideEmpty: true, items: [{ key: 'a', label: 'A', value: null }, { key: 'b', label: 'B', value: 'two' }] },
      slots: { 'value-b': ({ item }: any) => h('strong', `<<${item.value}>>`) },
      global: { stubs }
    })
    expect(wrapper.findAll('dt').map(dt => dt.text())).toEqual(['B'])
    expect(wrapper.find('dd strong').text()).toBe('<<two>>')
  })
})

describe('PageTabs and useTabQuery', () => {
  const tabs = [{ value: 'overview', label: 'Overview' }, { value: 'tickets', label: 'Tickets', count: 3 }, { value: 'hardware', label: 'Hardware' }]

  it('is a tab list with one tab stop; arrows, Home and End move and select', async () => {
    const wrapper = mount(PageTabs, { props: { modelValue: 'overview', tabs, idPrefix: 'machine' }, attachTo: document.body })
    const buttons = wrapper.findAll('[role="tab"]')
    expect(wrapper.find('[role="tablist"]').exists()).toBe(true)
    expect(buttons.map(b => b.attributes('tabindex'))).toEqual(['0', '-1', '-1'])
    expect(buttons[0]!.attributes('aria-selected')).toBe('true')
    expect(buttons[1]!.attributes('aria-controls')).toBe('machine-panel-tickets')
    expect(buttons[1]!.text()).toContain('3')

    await buttons[0]!.trigger('keydown', { key: 'ArrowRight' })
    await buttons[0]!.trigger('keydown', { key: 'ArrowLeft' })
    await buttons[0]!.trigger('keydown', { key: 'End' })
    await buttons[2]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')!.map(e => e[0])).toEqual(['tickets', 'hardware', 'hardware', 'hardware'])
    wrapper.unmount()
  })

  it('keeps the tab in ?tab=, the default tab as the bare URL, and ignores unknown values', async () => {
    const router = await makeRouter('/dashboard/machines/m1?tab=tickets&x=1')
    let tab!: ReturnType<typeof useTabQuery<'overview' | 'tickets'>>
    mount({ setup() { tab = useTabQuery(['overview', 'tickets'] as const, 'overview'); return () => null } }, { global: { plugins: [router] } })
    expect(tab.value).toBe('tickets')

    tab.value = 'overview'
    await new Promise(r => setTimeout(r, 0))
    expect(router.currentRoute.value.fullPath).toBe('/dashboard/machines/m1?x=1')
    tab.value = 'tickets'
    await new Promise(r => setTimeout(r, 0))
    expect(router.currentRoute.value.query).toEqual({ x: '1', tab: 'tickets' })

    await router.push('/dashboard/machines/m1?tab=nonsense')
    expect(tab.value).toBe('overview')
  })
})

describe('page chrome', () => {
  it('PageHeader: one h1, back link to the list, status, meta, actions and tabs', () => {
    const wrapper = mount(PageHeader, {
      props: { title: 'L01-OP100', backTo: '/dashboard/machines', backLabel: 'Machines' },
      slots: { status: () => h('span', 'Active'), meta: () => 'Line 01', actions: () => h('button', 'New ticket'), tabs: () => h('nav', 'tabs') },
      global: { stubs }
    })
    expect(wrapper.findAll('h1')).toHaveLength(1)
    expect(wrapper.find('h1').text()).toBe('L01-OP100')
    expect(wrapper.find('[data-testid="page-back"]').attributes('href')).toBe('/dashboard/machines')
    expect(wrapper.text()).toContain('Active')
    expect(wrapper.text()).toContain('Line 01')
    expect(wrapper.text()).toContain('New ticket')
    expect(wrapper.find('nav').exists()).toBe(true)
  })

  it('PageSection: heading with count, actions, footer; plain drops the box', () => {
    const boxed = mount(PageSection, { props: { title: 'Tickets', count: 4, description: 'Open ones' }, slots: { default: () => 'body', actions: () => h('button', 'Add'), footer: () => 'more' } })
    expect(boxed.find('h2').text()).toMatch(/^Tickets\s*4$/)
    expect(boxed.classes()).toContain('border')
    expect(boxed.text()).toContain('Open ones')
    expect(boxed.text()).toContain('more')
    const plain = mount(PageSection, { props: { title: 'Facts', plain: true, level: 3 }, slots: { default: () => 'body' } })
    expect(plain.find('h3').exists()).toBe(true)
    expect(plain.classes()).not.toContain('border')
  })

  it('DetailLayout: main column and a facts rail (omitted without content)', () => {
    const both = mount(DetailLayout, { slots: { default: () => 'main', rail: () => 'facts' } })
    expect(both.find('[data-detail-main]').text()).toBe('main')
    expect(both.find('aside[data-detail-rail]').text()).toBe('facts')
    expect(mount(DetailLayout, { slots: { default: () => 'main' } }).find('aside').exists()).toBe(false)
  })

  it('PageState: not found names the reference and links back; an error can be retried', async () => {
    const missing = mount(PageState, { props: { kind: 'not-found', entity: 'station', reference: 'OP-999', backTo: '/dashboard/machines', backLabel: 'All machines' }, global: { stubs } })
    expect(missing.find('h1').text()).toBe('No station found')
    expect(missing.text()).toContain('OP-999')
    expect(missing.find('[data-testid="page-state-back"]').attributes('href')).toBe('/dashboard/machines')
    expect(missing.find('[data-testid="page-state-retry"]').exists()).toBe(false)

    const forbidden = mount(PageState, { props: { kind: 'forbidden', entity: 'controller' }, global: { stubs } })
    expect(forbidden.text()).toContain('You do not have access to this controller')

    const failed = mount(PageState, { props: { kind: 'error', entity: 'station', message: 'Backend unreachable' }, global: { stubs } })
    expect(failed.text()).toContain('Backend unreachable')
    await failed.find('[data-testid="page-state-retry"]').trigger('click')
    expect(failed.emitted('retry')).toHaveLength(1)
  })

  it('StatusBadge always says the state in words; EmptyState says what is missing', () => {
    const badge = mount(StatusBadge, { props: { tone: 'bad', label: 'Offline' } })
    expect(badge.text()).toBe('Offline')
    expect(badge.attributes('data-tone')).toBe('bad')
    const empty = mount(EmptyState, { props: { title: 'No open ticket for this station.', description: 'New tickets appear here.' }, slots: { default: () => h('button', 'New ticket') } })
    expect(empty.text()).toContain('No open ticket for this station.')
    expect(empty.find('button').text()).toBe('New ticket')
  })

  it('Timeline: entries in the given order with time, kind, actor and a link; an empty text otherwise', () => {
    const wrapper = mount(Timeline, {
      props: { entries: [
        { id: 1, at: '2026-11-14T20:30:31Z', title: 'Ticket created', detail: 'Alarm 7301', actor: 'MachineController', kind: 'Emergency Repair', tone: 'bad', to: '/dashboard/tickets/t1' },
        { id: 2, at: null, title: 'Commissioned' }
      ] },
      global: { stubs }
    })
    const items = wrapper.findAll('li')
    expect(items).toHaveLength(2)
    expect(items[0]!.find('a').attributes('href')).toBe('/dashboard/tickets/t1')
    expect(items[0]!.find('time').attributes('datetime')).toBe('2026-11-14T20:30:31Z')
    expect(items[0]!.text()).toContain('Emergency Repair')
    expect(items[0]!.text()).toContain('MachineController')
    expect(items[1]!.find('time').exists()).toBe(false)
    expect(mount(Timeline, { props: { entries: [], empty: 'Nothing logged.' } }).text()).toBe('Nothing logged.')
  })
})

describe('EntityLink', () => {
  it('links every kind to its own page', () => {
    const href = (props: Record<string, unknown>) => mount(EntityLink, { props: props as any, global: { stubs } }).find('a').attributes('href')
    expect(href({ kind: 'machine', id: 'm-1', name: 'OP10' })).toBe('/dashboard/machines/m-1')
    expect(href({ kind: 'controller', id: 'c-1', name: 'IPC-1' })).toBe('/dashboard/clients/c-1')
    expect(href({ kind: 'controller', name: 'IPC-1' })).toBe('/dashboard/clients/IPC-1')
    expect(href({ kind: 'ticket', id: 't-1' })).toBe('/dashboard/tickets/t-1')
    expect(href({ kind: 'user', id: 'u-1' })).toBe('/dashboard/users/u-1')
    expect(href({ kind: 'inventory', id: 'p-1' })).toBe('/dashboard/inventory/p-1')
  })

  it('shows the label, then the name, then the id; plain text when there is nothing to link to', () => {
    expect(mount(EntityLink, { props: { kind: 'machine', id: 'm-1', name: 'OP10', label: 'Loader' }, global: { stubs } }).text()).toBe('Loader')
    expect(mount(EntityLink, { props: { kind: 'machine', id: 'm-1', name: 'OP10' }, global: { stubs } }).text()).toBe('OP10')
    const none = mount(EntityLink, { props: { kind: 'user', name: 'Anna' }, global: { stubs } })
    expect(none.find('a').exists()).toBe(false)
    expect(none.text()).toBe('Anna')
  })
})

describe('layout breadcrumb and sidebar on detail routes', () => {
  const titles = { '/dashboard/clients': 'Client PCs', '/dashboard/machines': 'Machines', '/dashboard/tickets/templates': 'Ticket Templates' }

  it('names an id segment by what its page registered, a fixed segment by its sidebar title', () => {
    const id = '008ed0dd-9223-54b8-a191-8d76b5af4f3f'
    const trail = buildBreadcrumbTrail(`/dashboard/machines/${id}?tab=hardware`, { [`/dashboard/machines/${id}`]: 'L01-OP100' }, titles)
    expect(trail.map(l => l.title)).toEqual(['Home', 'Dashboard', 'Machines', 'L01-OP100'])
    expect(trail.at(-1)!.href).toBe(`/dashboard/machines/${id}`)
    expect(buildBreadcrumbTrail('/dashboard/clients/IPC-L01', {}, titles).map(l => l.title)).toEqual(['Home', 'Dashboard', 'Client PCs', 'IPC-L01'])
    expect(buildBreadcrumbTrail('/dashboard/tickets/templates', {}, titles).map(l => l.title)).toEqual(['Home', 'Dashboard', 'Tickets', 'Ticket Templates'])
  })

  it('never shows a bare uuid or number while the entity is still loading', () => {
    expect(buildBreadcrumbTrail('/dashboard/machines/008ed0dd-9223-54b8-a191-8d76b5af4f3f', {}, titles).at(-1)!.title).toBe('Details')
    expect(buildBreadcrumbTrail('/dashboard/x/42').at(-1)!.title).toBe('Details')
    expect(buildBreadcrumbTrail('/').map(l => l.title)).toEqual(['Home'])
  })

  it('the sidebar keeps the list entry active on its detail routes, the most specific entry winning', () => {
    const links = collectNavLinks(navMenu, navMenuBottom)
    expect(links).toContain('/dashboard/machines')
    expect(activeNavLink(links, '/dashboard/machines')).toBe('/dashboard/machines')
    expect(activeNavLink(links, '/dashboard/machines/008ed0dd?tab=hardware')).toBe('/dashboard/machines')
    expect(activeNavLink(links, '/dashboard/clients/IPC-1/')).toBe('/dashboard/clients')
    expect(activeNavLink(links, '/dashboard/tickets/t-1')).toBe('/dashboard/tickets')
    expect(activeNavLink(links, '/dashboard/tickets/templates')).toBe('/dashboard/tickets/templates')
    expect(activeNavLink(links, '/dashboard/machine-groups/g1')).toBe('/dashboard/machine-groups')
    expect(activeNavLink(links, '/dashboard/overview')).toBe('/dashboard')
    expect(activeNavLink(links, '/dashboard/search')).toBeNull()
    expect(activeNavLink(links, undefined)).toBeNull()
  })
})

describe('utils/stationStatus and date formatting', () => {
  it('names station, PLC, controller and ticket states the same way everywhere', () => {
    expect(stationStatus('active')).toEqual({ label: 'Active', tone: 'ok' })
    expect(stationStatus(null)).toEqual({ label: 'Active', tone: 'ok' })
    expect(stationStatus('maintenance').tone).toBe('warn')
    expect(stationStatus('dismantled')).toEqual({ label: 'Dismantled', tone: 'neutral' })
    expect(operationalState('faulted')).toEqual({ label: 'Faulted', tone: 'bad' })
    expect(operationalState('UNKNOWN')).toEqual({ label: 'No signal', tone: 'neutral' })
    expect(ticketStatus('InProgress').label).toBe('In progress')
    expect(ticketIsOpen('Pending')).toBe(true)
    expect(ticketIsOpen('Resolved')).toBe(false)
  })

  it('a controller is online for five minutes after its last report', () => {
    const now = Date.parse('2026-11-16T10:00:00Z')
    expect(controllerOnline('2026-11-16T09:56:00Z', now)).toBe(true)
    expect(controllerOnline('2026-11-16T09:54:59Z', now)).toBe(false)
    expect(controllerState(null, now).label).toBe('Never reported')
    expect(controllerState('2026-11-16T09:00:00Z', now)).toEqual({ label: 'Offline', tone: 'bad' })
  })

  it('a missing reading is a dash, never 0; dates are sortable', () => {
    expect(formatReading(null)).toBe('—')
    expect(formatReading(Number.NaN)).toBe('—')
    expect(formatReading(0)).toBe('0.0')
    expect(formatReading(12.345, 2)).toBe('12.35')
    const local = new Date(2026, 10, 4, 7, 5, 9)
    expect(formatDateTime(local)).toBe('2026-11-04 07:05')
    expect(formatDateTime(local, true)).toBe('2026-11-04 07:05:09')
    expect(formatDate(local)).toBe('2026-11-04')
    expect(formatDateTime(null)).toBe('—')
    expect(formatDateTime('not a date')).toBe('—')
  })
})
