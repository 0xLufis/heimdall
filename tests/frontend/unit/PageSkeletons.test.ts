import fs from 'node:fs'
import path from 'node:path'
import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { renderToString } from 'vue/server-renderer'
import { createSSRApp, h } from 'vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'
import SkeletonTableRows from '~/components/skeletons/SkeletonTableRows.vue'
import { Skeleton } from '~/components/ui/skeleton'
import { PAGE_SKELETON_VARIANTS, isRegisteredSkeletonRoute, resolvePageSkeleton, skeletonWidth } from '~/utils/pageSkeleton'
import { createRouteSkeletonState, shouldShowRouteSkeleton } from '~/composables/useRouteSkeleton'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { navMenu } from '~/constants/menus'

const webRoot = path.resolve(__dirname, '../../../src/frontend/web')

describe('page skeleton route mapping', () => {
  it.each([
    ['/dashboard', 'overview'],
    ['/dashboard/overview', 'overview'],
    ['/dashboard/tickets', 'table'],
    ['/dashboard/tickets/TKT-000042', 'detail'],
    ['/dashboard/tickets/new', 'form'],
    ['/dashboard/tickets/templates', 'workbench'],
    ['/dashboard/machines', 'table'],
    ['/dashboard/machines/008ed0dd-9223-54b8-a191-8d76b5af4f3f', 'detail'],
    ['/dashboard/machine-groups', 'cards'],
    ['/dashboard/machine-groups/0f6c1d2e-1111-4a2b-9c3d-000000000001', 'detail'],
    ['/dashboard/personnel-groups', 'table'],
    ['/dashboard/personnel-groups/pg-1', 'detail'],
    ['/dashboard/dedications', 'table'],
    ['/dashboard/clients', 'table'],
    ['/dashboard/clients/IPC-L01-01', 'detail'],
    ['/dashboard/inventory', 'table'],
    ['/dashboard/inventory/abc', 'detail'],
    ['/dashboard/inventory/new', 'form'],
    ['/dashboard/telemetry', 'charts'],
    ['/dashboard/analytics', 'charts'],
    ['/dashboard/users', 'table'],
    ['/dashboard/users/u-1', 'detail'],
    ['/dashboard/scripts', 'workbench'],
    ['/dashboard/map', 'canvas'],
    ['/dashboard/users/?tab=x', 'table'],
    ['/dashboard/something-new', 'table']
  ])('%s -> %s', (route, variant) => {
    expect(resolvePageSkeleton(route)).toBe(variant)
  })

  it('maps every in-app sidebar page to a known variant', () => {
    for (const item of navMenu.flatMap(g => g.items) as { link: string; external?: boolean }[]) {
      if (item.external) continue
      expect(PAGE_SKELETON_VARIANTS).toContain(resolvePageSkeleton(item.link))
    }
  })

  it('tells registered routes from the table fallback', () => {
    expect(isRegisteredSkeletonRoute('/dashboard/admin/pki')).toBe(true)
    expect(isRegisteredSkeletonRoute('/dashboard/users/u-1?tab=x')).toBe(true)
    expect(isRegisteredSkeletonRoute('/dashboard/something-new')).toBe(false)
  })

  it('uses deterministic widths so server and client renders match', () => {
    expect(skeletonWidth(3, 2)).toBe(skeletonWidth(3, 2))
    expect(new Set([0, 1, 2, 3, 4, 5, 6].map(i => skeletonWidth(i))).size).toBeGreaterThan(3)
  })
})

describe('skeleton components', () => {
  it('base Skeleton pulses but honours reduced motion', () => {
    const cls = mount(Skeleton).classes()
    expect(cls).toContain('animate-pulse')
    expect(cls).toContain('motion-reduce:animate-none')
    const css = fs.readFileSync(path.join(webRoot, 'app/assets/css/tailwind.css'), 'utf-8')
    expect(css).toMatch(/prefers-reduced-motion: reduce\)\s*\{\s*\.animate-pulse\s*\{\s*animation: none/)
  })

  it('SkeletonTable renders the requested rows and columns', () => {
    const wrapper = mount(SkeletonTable, { props: { rows: 3, columns: 4, toolbar: false } })
    const rows = wrapper.findAll('[data-skeleton-part="table"] > div > div')
    // header + 3 rows
    expect(rows).toHaveLength(4)
    expect(rows[1]!.findAll(':scope > div')).toHaveLength(4)
  })

  it('SkeletonStatTiles and SkeletonCardGrid follow count and grid classes', () => {
    const tiles = mount(SkeletonStatTiles, { props: { count: 5, gridClass: 'grid-cols-2 lg:grid-cols-5 gap-3' } })
    expect(tiles.findAll('[data-skeleton-part="stat-tiles"] > div')).toHaveLength(5)
    expect(tiles.classes()).toContain('lg:grid-cols-5')
    expect(tiles.classes()).toContain('gap-3')
    expect(tiles.classes()).not.toContain('gap-4')

    const grid = mount(SkeletonCardGrid, { props: { count: 2, cardClass: 'h-72' } })
    const cards = grid.findAll('[data-skeleton-part="card-grid"] > div')
    expect(cards).toHaveLength(2)
    expect(cards[0]!.classes()).toContain('h-72')
  })

  it('SkeletonStatTiles has a compact icon-and-value layout of the same height as those tiles', () => {
    const tiles = mount(SkeletonStatTiles, { props: { count: 3, layout: 'compact' } })
    const cells = tiles.findAll('[data-skeleton-part="stat-tiles"] > div')
    expect(cells).toHaveLength(3)
    expect(cells[0]!.classes()).toContain('h-[72px]')
  })

  it('SkeletonTableRows fills a real table body with placeholder rows', () => {
    const wrapper = mount({
      components: { SkeletonTableRows },
      template: '<table><tbody><SkeletonTableRows :rows="3" :columns="6" /></tbody></table>'
    })
    const rows = wrapper.findAll('tr[data-skeleton-part="table-row"]')
    expect(rows).toHaveLength(3)
    expect(rows[0]!.findAll('td')).toHaveLength(6)
    expect(rows[0]!.attributes('aria-hidden')).toBe('true')
  })

  it('SkeletonPanes renders the detail and workbench layouts', () => {
    expect(mount(SkeletonPanes).find('[data-skeleton-part="detail"]').exists()).toBe(true)
    expect(mount(SkeletonPanes, { props: { layout: 'workbench' } }).find('[data-skeleton-part="workbench"]').exists()).toBe(true)
  })

  it.each(PAGE_SKELETON_VARIANTS)('SkeletonPage %s is an accessible busy region', (variant) => {
    const wrapper = mount(SkeletonPage, { props: { variant } })
    const root = wrapper.find('[role="status"]')
    expect(root.attributes('aria-busy')).toBe('true')
    expect(root.attributes('data-skeleton')).toBe(variant)
    expect(wrapper.text()).toContain('Loading')
    expect(wrapper.findAll('[data-slot="skeleton"]').length).toBeGreaterThan(0)
  })

  it('SkeletonPage can leave out the page header', () => {
    expect(mount(SkeletonPage, { props: { variant: 'table' } }).find('[data-skeleton-part="page-header"]').exists()).toBe(true)
    expect(mount(SkeletonPage, { props: { variant: 'table', header: false } }).find('[data-skeleton-part="page-header"]').exists()).toBe(false)
  })

  it('renders the same markup on the server and the client (no hydration mismatch)', async () => {
    for (const variant of PAGE_SKELETON_VARIANTS) {
      const first = await renderToString(createSSRApp({ render: () => h(SkeletonPage, { variant }) }))
      const second = await renderToString(createSSRApp({ render: () => h(SkeletonPage, { variant }) }))
      expect(first).toBe(second)
      expect(first).toContain(`data-skeleton="${variant}"`)
    }
  })
})

describe('route-level skeleton state', () => {
  const r = (p: string, layout?: unknown) => ({ path: p, meta: layout === undefined ? {} : { layout } })

  it('shows only for a move to another dashboard-layout page', () => {
    expect(shouldShowRouteSkeleton(r('/dashboard/machines'), r('/dashboard'))).toBe(true)
    expect(shouldShowRouteSkeleton(r('/dashboard/machines', 'shadcn-dashboard'), r('/dashboard'))).toBe(true)
    // Same page, different query: the page stays on screen.
    expect(shouldShowRouteSkeleton(r('/dashboard/tickets'), r('/dashboard/tickets'))).toBe(false)
    // Kiosk page without the layout, and pages outside the dashboard.
    expect(shouldShowRouteSkeleton(r('/dashboard/tickets/monitor', false), r('/dashboard/tickets'))).toBe(false)
    expect(shouldShowRouteSkeleton(r('/auth/login'), r('/dashboard'))).toBe(false)
  })

  it('starts with the target variant and ends on page load', () => {
    const state = createRouteSkeletonState()
    expect(state.active.value).toBe(false)
    state.start(r('/dashboard/tickets/TKT-1'), r('/dashboard/tickets'))
    expect(state.active.value).toBe(true)
    expect(state.variant.value).toBe('detail')
    expect(state.targetPath.value).toBe('/dashboard/tickets/TKT-1')
    state.end()
    expect(state.active.value).toBe(false)
    expect(state.targetPath.value).toBeNull()
  })

  it('ignores navigations that keep the page', () => {
    const state = createRouteSkeletonState()
    state.start(r('/dashboard/users'), r('/dashboard/users'))
    expect(state.active.value).toBe(false)
  })

  it('the dashboard layout swaps the page for the skeleton while a navigation loads', () => {
    const layout = fs.readFileSync(path.join(webRoot, 'app/layouts/shadcn-dashboard.vue'), 'utf-8')
    expect(layout).toContain('useRouteSkeleton()')
    expect(layout).toMatch(/<SkeletonPage v-if="routeSkeleton\.active\.value"/)
    expect(layout).toMatch(/v-show="!routeSkeleton\.active\.value"/)
    const composable = fs.readFileSync(path.join(webRoot, 'app/composables/useRouteSkeleton.ts'), 'utf-8')
    expect(composable).toContain("'page:loading:end'")
  })
})

describe('useInitialLoad', () => {
  it('shows the skeleton until the first load settles, also on failure', async () => {
    const ok = useInitialLoad()
    expect(ok.showSkeleton.value).toBe(true)
    await expect(ok.track(Promise.resolve(42))).resolves.toBe(42)
    expect(ok.showSkeleton.value).toBe(false)

    const failing = useInitialLoad()
    await expect(failing.track(() => Promise.reject(new Error('down')))).rejects.toThrow('down')
    expect(failing.showSkeleton.value).toBe(false)
  })

  it('skips the skeleton when data is already there', () => {
    let rows = 0
    const load = useInitialLoad(() => rows > 0)
    expect(load.showSkeleton.value).toBe(true)
    rows = 3
    // `hasData` is read reactively in pages; here a fresh read shows the rule.
    expect(useInitialLoad(() => rows > 0).showSkeleton.value).toBe(false)
  })

  it('markSettled ends the skeleton without a tracked promise', () => {
    const load = useInitialLoad()
    load.markSettled()
    expect(load.showSkeleton.value).toBe(false)
  })
})

describe('pages render skeletons for their first load', () => {
  const read = (rel: string) => fs.readFileSync(path.join(webRoot, 'app/pages/dashboard', rel), 'utf-8')

  it.each([
    ['overview.vue', /<template v-if="showSkeleton">\s*<SkeletonStatTiles :count="6"/],
    ['machines/index.vue', /SkeletonTable v-if="!machinesLoaded"/],
    ['clients/index.vue', /isLoading \|\| showSkeleton/],
    ['inventory/index.vue', /registry\.loading\.value \|\| registryFirstLoad\.value/],
    ['users/index.vue', /SkeletonTable v-if="showSkeleton"/],
    ['scripts/index.vue', /SkeletonPanes v-if="showSkeleton" layout="workbench"/],
    ['telemetry/index.vue', /SkeletonStatTiles v-if="stationsFirstLoad"/],
    ['tickets/index.vue', /SkeletonTable v-if="ticketsFirstLoad"/],
    ['tickets/[id].vue', /SkeletonPanes v-if="isLoading && !localTicket" layout="detail"/],
    ['analytics/index.vue', /SkeletonCardGrid v-else-if="summaryLoading"/],
    ['admin/system-settings.vue', /SkeletonPage v-if="showSkeleton" variant="form"/],
    ['telemetry/configure.vue', /SkeletonCardGrid v-if="showSkeleton"/],
    ['telemetry/stream.vue', /SkeletonPanes v-if="showSkeleton" layout="detail"/],
    ['telemetry/templates.vue', /<template v-if="showSkeleton">/],
    ['tickets/templates/index.vue', /SkeletonCardGrid v-if="showSkeleton"/],
    ['map.vue', /v-if="anchorsFirstLoad"/],
    ['security-groups.vue', /SkeletonTableRows v-if="mappingsFirstLoad"/],
    ['admin/pki/index.vue', /SkeletonCardGrid v-if="showSkeleton"/],
    ['escalations/index.vue', /<template v-if="showSkeleton">\s*<SkeletonStatTiles :count="4"/],
    ['escalations/matrix.vue', /<template v-if="showSkeleton">\s*<SkeletonTable/]
  ])('%s', (file, pattern) => {
    expect(read(file)).toMatch(pattern)
  })

  it.each([
    ['tickets/DelegationsManager.vue', /SkeletonTable v-if="showSkeleton"/],
    ['tickets/MachineGroupManager.vue', /v-if="showSkeleton \|\| \(isLoading && groups\.length === 0\)"/],
    ['groups/MachineGroupOverview.vue', /SkeletonCardGrid v-if="showSkeleton"/],
    ['map/InteractiveMapCanvas.vue', /v-if="isLoading"[^>]*data-skeleton-part="canvas"/],
    ['templates/TemplateVisualEditor.vue', /v-if="showSkeleton \|\| \(isLoading && filteredTemplates\.length === 0\)"/],
    ['admin/AutomationApiKeysPanel.vue', /SkeletonTableRows v-if="keysFirstLoad"/],
    ['admin/CertificatesSettingsTab.vue', /SkeletonCardGrid v-if="showSkeleton"/],
    ['settings/SettingsSecurityTab.vue', /SkeletonCardGrid v-if="showSkeleton"/],
    ['analytics/TelemetryTrendVisualizer.vue', /v-if="chartFirstLoad"/]
  ])('component %s', (file, pattern) => {
    expect(fs.readFileSync(path.join(webRoot, 'app/components', file), 'utf-8')).toMatch(pattern)
  })
})

