import fs from 'node:fs'
import path from 'node:path'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createSSRApp, h, ref, type Component } from 'vue'
import { renderToString } from 'vue/server-renderer'

/**
 * Skeleton coverage of the dashboard: every page that loads its data on the client renders a skeleton
 * in the server HTML and during its first client load (a static sweep over the page sources and the
 * components they render), and the pages whose data loads inside child components show those
 * skeletons on the server and on mount, then swap to content.
 */

const routeState = vi.hoisted(() => ({ params: {} as Record<string, string>, query: {} as Record<string, string>, path: '/dashboard' }))
vi.mock('vue-router', () => ({
  useRoute: () => routeState,
  useRouter: () => ({ push: vi.fn(), replace: vi.fn() })
}))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))
// An IT/system administrator: every capability flag is on, so all admin sections render.
const adminSession = vi.hoisted(() => ({ create: null as null | (() => unknown) }))
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  const { ref: vueRef } = await import('vue')
  const session: Record<string, unknown> = {
    userRole: vueRef('system_admin'),
    user: vueRef({ id: 'u-admin', name: 'Plant Admin', email: 'admin@heimdall.dev' }),
    dedicationTier: vueRef('manager'),
    simulatedPersona: vueRef(null),
    adminRoleDelegation: vueRef(null)
  }
  // Spread by useRbacPermission, so the capability flags have to be own keys.
  for (const flag of ['isAuthenticated', 'isAdmin', 'isSystemAdmin', 'isHeimdallAdmin', 'isItAdmin', 'isItSiteAdmin', 'canAdministerSystem',
    'canManageActiveDirectory', 'canManageEndpoints', 'canManageFunctionalSettings', 'canManageUsers', 'canCreateRoles', 'canExecuteRemote']) {
    session[flag] = vueRef(true)
  }
  session.isPersonaSimulationAllowed = vueRef(false)
  session.isSwitchingOrg = vueRef(false)
  const auth = new Proxy(session, {
    get: (target, key: string) => key in target ? target[key] : (typeof key === 'string' && /^(is|can|has)[A-Z]/.test(key) ? vueRef(true) : vi.fn())
  })
  adminSession.create = () => auth
  return { ...actual, useAuthSession: () => auth }
})

import { ERROR_TEMPLATES } from '~/utils/errorTemplateEngine'

const webRoot = path.resolve(__dirname, '../../../src/frontend/web')
const appRoot = path.join(webRoot, 'app')

// ─── Static sweep ────────────────────────────────────────────────────────────

function walk(dir: string): string[] {
  return fs.readdirSync(dir, { withFileTypes: true }).flatMap(e =>
    e.isDirectory() ? walk(path.join(dir, e.name)) : e.name.endsWith('.vue') ? [path.join(dir, e.name)] : [])
}

/** The bodies of every `onMounted(...)` call in a source (balanced parentheses). */
function mountedBodies(src: string): string {
  const bodies: string[] = []
  let at = 0
  while ((at = src.indexOf('onMounted(', at)) >= 0) {
    let depth = 0
    let end = at + 'onMounted'.length
    for (; end < src.length; end++) {
      if (src[end] === '(') depth++
      else if (src[end] === ')' && --depth === 0) break
    }
    bodies.push(src.slice(at, end + 1))
    at = end
  }
  return bodies.join('\n')
}

/** Loads data on the client: an `onMounted` that fetches / loads / refreshes / tracks, or passes a loader directly. */
function loadsOnMount(src: string): boolean {
  const body = mountedBodies(src)
  return /\b(\$fetch|fetch[A-Z]\w*|load[A-Z]?\w*|refresh\w*|track\w*)\s*\(/.test(body) || /onMounted\(\s*(fetch|load|refresh)\w*\s*\)/.test(body)
}

/** Renders a skeleton for that load: the first-load composable or a skeleton component in the template. */
function rendersSkeleton(src: string): boolean {
  return /useInitialLoad\(/.test(src) || /<Skeleton[\s>A-Z]/.test(src)
}

const rel = (file: string) => path.relative(appRoot, file).split(path.sep).join('/')

/** Page file → route path (`[id]` segments become a sample id). */
function routeOf(file: string): string {
  const route = rel(file).replace(/^pages/, '').replace(/\.vue$/, '').replace(/\/index$/, '').replace(/\[\.\.\.\w+\]/, 'any').replace(/\[\w+\]/g, 'x-1')
  return route || '/'
}

/** Components a page renders from its imports (not dialogs, drawers or modals, which open on demand). */
function renderedComponents(src: string): string[] {
  return [...src.matchAll(/^import (\w+)(?:, \{[^}]*\})? from '[~@]\/components\/([^']+\.vue)'/gm)]
    .filter(([, name]) => !/Modal|Dialog|Drawer|Sheet/.test(name!))
    .map(([, , file]) => `components/${file}`)
}

/** Pages outside the dashboard layout (no layout chrome, no route skeleton), with the reason. */
const OUTSIDE_DASHBOARD_LAYOUT: Record<string, string> = {
  'pages/admin/studio/[...slug].vue': 'Nuxt Studio host page without layout; the studio app renders itself',
  'pages/dashboard/tickets/monitor.vue': 'Full-screen kiosk monitor without layout; it is not navigated to inside the dashboard'
}

/** Dashboard pages that load on the client but render without a skeleton on purpose. */
const PAGE_ALLOW_LIST: Record<string, string> = {
  'pages/dashboard/tickets/new.vue': 'Creation form usable from the first paint; the load only fills technician suggestions and restores a draft',
  'pages/dashboard/inventory/new.vue': 'Intake form usable from the first paint; the load only fills the template picker and indexed-field hints'
}

/** Components rendered by dashboard pages that load on mount without a skeleton of their own, on purpose. */
const COMPONENT_ALLOW_LIST: Record<string, string> = {
  'components/analytics/AlertRulesManager.vue': 'Loads only the metric catalogue for the pickers of its metrics sub-tab; alerts and rules come from the page',
  'components/lua/DynamicUiExtensions.vue': 'Optional Lua UI extensions of a zone; rendered behind the station page\'s detail skeleton and empty until its scripts load',
  'components/map/TelemetryBubblePresetPicker.vue': 'Popover picker; loads the user\'s saved bubble presets, shown when it opens',
  'components/machines/MachineToolbar.vue': 'Loads only the organisation types of a filter dropdown',
  'components/lua/LuaAccessGrantsPanel.vue': 'Rendered only after the script loaded behind the page\'s detail skeleton; shows its own loading line',
  'components/tickets/MachineSearchCombobox.vue': 'Loads the options of a search dropdown, shown when it opens',
  'components/tasks/MentionedInTasksPanel.vue': 'Rendered only after the ticket / station loaded behind the page\'s detail skeleton; shows its own loading line',
  'components/tickets/TicketLinkedTasksPanel.vue': 'Rendered only after the ticket loaded behind the page\'s detail skeleton; shows its own loading state',
  'components/tickets/TicketMetricsOverview.vue': 'Rendered behind the tickets page\'s stat-tile skeleton; the stoppage figures update in place'
}

const pageFiles = [...walk(path.join(appRoot, 'pages/dashboard')), ...walk(path.join(appRoot, 'pages/admin'))].sort()
const read = (relPath: string) => fs.readFileSync(path.join(appRoot, relPath), 'utf-8')

describe('skeleton coverage sweep', () => {
  it('finds the dashboard pages', () => {
    expect(pageFiles.length).toBeGreaterThan(30)
  })

  it('only the listed pages leave the dashboard layout', () => {
    const outside = pageFiles.map(rel).filter(f => /layout:\s*false/.test(read(f)))
    expect(outside.sort()).toEqual(Object.keys(OUTSIDE_DASHBOARD_LAYOUT).sort())
  })

  it('every dashboard page is registered in the route skeleton map', async () => {
    const { isRegisteredSkeletonRoute } = await import('~/utils/pageSkeleton')
    const unregistered = pageFiles.map(rel).filter(f => !(f in OUTSIDE_DASHBOARD_LAYOUT)).map(f => routeOf(path.join(appRoot, f)))
      .filter(route => !isRegisteredSkeletonRoute(route))
    expect(unregistered).toEqual([])
  })

  it('every dashboard page that loads on mount renders a skeleton (or is allow-listed with a reason)', () => {
    const missing = pageFiles.map(rel)
      .filter(f => !(f in OUTSIDE_DASHBOARD_LAYOUT) && !(f in PAGE_ALLOW_LIST))
      .filter(f => loadsOnMount(read(f)) && !rendersSkeleton(read(f)))
    expect(missing, 'pages loading on mount without useInitialLoad / a skeleton').toEqual([])
  })

  it('every component a dashboard page renders that loads on mount renders a skeleton (or is allow-listed)', () => {
    const missing = new Set<string>()
    for (const page of pageFiles.map(rel)) {
      if (page in OUTSIDE_DASHBOARD_LAYOUT) continue
      for (const component of renderedComponents(read(page))) {
        if (component in COMPONENT_ALLOW_LIST) continue
        const src = read(component)
        if (loadsOnMount(src) && !rendersSkeleton(src)) missing.add(`${component} (in ${page})`)
      }
    }
    expect([...missing], 'components loading on mount without useInitialLoad / a skeleton').toEqual([])
  })

  it('allow-list entries are still needed and carry a reason', () => {
    for (const [file, reason] of Object.entries({ ...PAGE_ALLOW_LIST, ...COMPONENT_ALLOW_LIST })) {
      expect(reason.length, file).toBeGreaterThan(20)
      const src = read(file)
      expect(loadsOnMount(src) && !rendersSkeleton(src), `${file} no longer needs its allow-list entry`).toBe(true)
    }
  })

  it('the sweep detects the client-load shapes the pages use', () => {
    expect(loadsOnMount('onMounted(() => { track(load()) })')).toBe(true)
    expect(loadsOnMount('onMounted(fetchData)')).toBe(true)
    expect(loadsOnMount('onMounted(async () => {\n  await Promise.all([fetchA(), loadB()])\n})')).toBe(true)
    expect(loadsOnMount("onMounted(() => { window.addEventListener('x', y) })")).toBe(false)
    expect(rendersSkeleton('<SkeletonTable v-if="x" />')).toBe(true)
    expect(rendersSkeleton('const { showSkeleton } = useInitialLoad()')).toBe(true)
    expect(rendersSkeleton('<div>Loading…</div>')).toBe(false)
  })
})

// ─── Rendered skeleton states of the pages whose data loads in child components ───────

const nuxtStates = new Map<string, any>()
let release: () => void = () => {}
let gate: Promise<void> = Promise.resolve()

/** Answers each API call once the gate opens, so a test sees the loading state first. */
function respond(url: string): unknown {
  if (url.startsWith('/api/v1/Technician/rules')) return [{ id: 'r-1', scopeType: 'Technology', target: 'Milling', technicianName: 'István Kovács', role: 'Manager' }]
  if (url.startsWith('/api/machine-groups/overview')) return { groups: [{ id: 'g-1', name: 'Battery Plant 01', parentId: null, groupType: 'Plant' }], rollups: {}, machineCount: 0, openTicketCount: 0, overdueTicketCount: 0, ticketsAvailable: true, dedications: null }
  if (url.startsWith('/api/machine-groups')) return [{ id: 'g-1', name: 'Battery Plant 01', parentId: null, machineTypes: ['Milling'] }]
  if (url.startsWith('/api/v1/ticket-templates/catalog')) return { revision: 3, revisions: [] }
  if (url.startsWith('/api/v1/ticket-templates')) return { templates: [{ ...ERROR_TEMPLATES[0]!, id: 't-live', errorCode: 'E-LIVE-01' }] }
  if (url.startsWith('/api/v1/SecurityGroupMapping')) return [{ id: 'm-1', idp: 'EntraID', groupId: 'grp-guid', displayName: 'Controls Engineers', mappedRole: 'engineer', isActive: true }]
  if (url.startsWith('/api/v1/activedirectory/ous')) return []
  if (url.startsWith('/api/v1/automation-api-keys')) return []
  if (url.startsWith('/api/pki/')) return url.includes('ca') && !url.includes('trusted') ? null : []
  return []
}

beforeEach(() => {
  nuxtStates.clear()
  routeState.params = {}
  routeState.query = {}
  gate = new Promise<void>(resolve => { release = resolve })
  vi.stubGlobal('definePageMeta', () => {})
  vi.stubGlobal('useState', (key: string, init?: () => unknown) => {
    if (!nuxtStates.has(key)) nuxtStates.set(key, ref(init ? init() : undefined))
    return nuxtStates.get(key)
  })
  // Auto-imported (no explicit import) in some components.
  vi.stubGlobal('useAuthSession', () => adminSession.create!())
  vi.stubGlobal('useRuntimeConfig', () => ({ public: {} }))
  vi.stubGlobal('useCookie', () => ref(null))
  vi.stubGlobal('$fetch', vi.fn(async (url: string) => { await gate; return respond(url) }))
  vi.stubGlobal('fetch', vi.fn(async () => { await gate; return { ok: true, text: async () => '0\nSECTION\n2\nENTITIES\n0\nENDSEC\n0\nEOF', json: async () => ({}) } }))
})

const stubs = {
  NuxtLink: { props: ['to'], template: '<a><slot /></a>' },
  SearchableTargetCombobox: { template: '<div />' },
  ClientOnly: { template: '<div><slot /></div>' }
}

/** Server render of a page: no `onMounted`, so this is the HTML the server sends. */
async function serverHtml(component: Component): Promise<string> {
  const app = createSSRApp({ render: () => h(component) })
  for (const [name, stub] of Object.entries(stubs)) app.component(name, stub as Component)
  app.directive('ctx', { getSSRProps: () => ({}) })
  app.config.globalProperties.$t = (key: string, fallback?: string) => fallback ?? key
  app.config.warnHandler = () => {}
  return renderToString(app)
}

async function settle() {
  release()
  await flushPromises()
  await new Promise(r => setTimeout(r, 0))
  await flushPromises()
}

// The first test imports and transforms the heavy page modules; under the full suite that takes a while.
describe('pages whose data loads in child components', { timeout: 30000 }, () => {
  it('/dashboard/delegations: skeleton stats and tab body on the server and on mount, then the roster', async () => {
    const Page = (await import('~/pages/dashboard/delegations.vue')).default
    const html = await serverHtml(Page)
    expect(html).toContain('data-testid="delegations-skeleton"')
    expect(html).toContain('data-skeleton-part="stat-tiles"')
    expect(html).not.toContain('Total Technicians')

    const wrapper = mount(Page, { global: { stubs } })
    expect(wrapper.find('[data-testid="delegations-skeleton"]').exists()).toBe(true)
    await settle()
    expect(wrapper.find('[data-testid="delegations-skeleton"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('Total Technicians')
    expect(wrapper.text()).toContain('Refresh Attendance')
  })

  it('/dashboard/machine-groups: overview and manage tabs show skeletons first', async () => {
    const Page = (await import('~/pages/dashboard/machine-groups/index.vue')).default
    const overviewHtml = await serverHtml(Page)
    expect(overviewHtml).toContain('data-skeleton-part="stat-tiles"')
    expect(overviewHtml).toContain('data-skeleton-part="card-grid"')

    routeState.query = { tab: 'manage' }
    const manageHtml = await serverHtml(Page)
    expect(manageHtml).toContain('data-testid="machine-group-tree-skeleton"')
    expect(manageHtml).not.toContain('No groups configured yet')

    const wrapper = mount(Page, { global: { stubs } })
    expect(wrapper.find('[data-testid="machine-group-tree-skeleton"]').exists()).toBe(true)
    await settle()
    expect(wrapper.find('[data-testid="machine-group-tree-skeleton"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('Total Groups')
    expect(wrapper.text()).toContain('Battery Plant 01')
  })

  it('/dashboard/machine-groups manage: a failed first load swaps the skeleton for the error', async () => {
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
      await gate
      if (url === '/api/machine-groups') throw Object.assign(new Error('down'), { data: { message: 'Backend unavailable' } })
      return []
    }))
    routeState.query = { tab: 'manage' }
    const Page = (await import('~/pages/dashboard/machine-groups/index.vue')).default
    const wrapper = mount(Page, { global: { stubs } })
    expect(wrapper.find('[data-testid="machine-group-tree-skeleton"]').exists()).toBe(true)
    await settle()
    expect(wrapper.find('[data-testid="machine-group-tree-skeleton"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('Backend unavailable')
  })

  it('/dashboard/tickets/templates: skeleton grid instead of the offline catalogue, filters keep the grid', async () => {
    const Page = (await import('~/pages/dashboard/tickets/templates/index.vue')).default
    const html = await serverHtml(Page)
    expect(html).toContain('data-testid="templates-skeleton"')

    const wrapper = mount(Page, { global: { stubs } })
    expect(wrapper.find('[data-testid="templates-skeleton"]').exists()).toBe(true)
    await settle()
    expect(wrapper.find('[data-testid="templates-skeleton"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('E-LIVE-01')

    // A filter change reloads the list: the grid stays (dimmed), no skeleton.
    gate = new Promise<void>(resolve => { release = resolve })
    const tab = wrapper.findAll('button').find(b => b.text().trim() === 'Prevention')
    expect(tab).toBeDefined()
    await tab!.trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="templates-skeleton"]').exists()).toBe(false)
    expect(wrapper.find('[aria-busy="true"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('E-LIVE-01')
    await settle()
    expect(wrapper.find('[aria-busy="true"]').exists()).toBe(false)
  })

  it('/dashboard/map: canvas, anchor list and KPI ticker skeletons', async () => {
    const Page = (await import('~/pages/dashboard/map.vue')).default
    const html = await serverHtml(Page)
    expect(html).toContain('data-skeleton-part="canvas"')
    expect(html).toContain('data-testid="map-anchors-skeleton"')
    expect(html).not.toContain('No pins assigned yet')

    const wrapper = mount(Page, { global: { stubs } })
    expect(wrapper.find('[data-testid="map-anchors-skeleton"]').exists()).toBe(true)
    expect(wrapper.find('[data-skeleton-part="canvas"]').exists()).toBe(true)
    await settle()
    expect(wrapper.find('[data-testid="map-anchors-skeleton"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('No pins assigned yet')
  })

  it('/dashboard/security-groups: skeleton rows in the mapping, OU and API key tables', async () => {
    const Page = (await import('~/pages/dashboard/security-groups.vue')).default
    const html = await serverHtml(Page)
    expect((html.match(/data-skeleton-part="table-row"/g) ?? []).length).toBe(4 + 4 + 3)
    expect(html).not.toContain('No directory group mappings defined yet')

    const wrapper = mount(Page, { global: { stubs } })
    expect(wrapper.findAll('[data-skeleton-part="table-row"]').length).toBe(11)
    await settle()
    expect(wrapper.findAll('[data-skeleton-part="table-row"]').length).toBe(0)
    expect(wrapper.text()).toContain('Controls Engineers')
    expect(wrapper.text()).toContain('No Active Directory OUs discovered.')
  })

  it('/dashboard/admin/pki: skeleton panels until the PKI state loads', async () => {
    const Page = (await import('~/pages/dashboard/admin/pki/index.vue')).default
    const html = await serverHtml(Page)
    for (const id of ['pki-ca-skeleton', 'pki-trust-store-skeleton', 'pki-certificates-skeleton']) expect(html).toContain(`data-testid="${id}"`)

    const wrapper = mount(Page, { global: { stubs } })
    expect(wrapper.find('[data-testid="pki-ca-skeleton"]').exists()).toBe(true)
    await settle()
    expect(wrapper.find('[data-testid="pki-ca-skeleton"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('Trust store')
    expect(wrapper.text()).toContain('Issued certificates')
  })
})
