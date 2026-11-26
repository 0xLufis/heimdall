import fs from 'node:fs'
import path from 'node:path'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import AppSidebar from '~/components/layout/AppSidebar.vue'
import { navMenu, navMenuBottom } from '~/constants/menus'
import { launcherPagesFromNav } from '~/utils/launcher/localProviders'
import {
  SIDEBAR_SECTIONS_STORAGE_KEY, parseCollapsedSections, readCollapsedSections, sectionContainsPath, writeCollapsedSections
} from '~/composables/useSidebarSections'

vi.stubGlobal('useAppConfig', () => ({ appSettings: {} }))
vi.stubGlobal('useCookie', (_key: string, opts: any) => ref(opts?.default ? opts.default() : {}))

const pagesDir = path.resolve(__dirname, '../../../src/frontend/web/app/pages')
const allLinks = () => [...navMenu.flatMap(g => g.items), ...navMenuBottom].map((i: any) => i.link as string)

/** Whether a sidebar link resolves to a page file (static, index, catch-all, or `/dashboard`'s alias). */
function pageExists(link: string): boolean {
  if (link === '/dashboard') return fs.readFileSync(path.join(pagesDir, 'dashboard/overview.vue'), 'utf-8').includes("alias: ['/dashboard']")
  const base = path.join(pagesDir, link)
  if (fs.existsSync(`${base}.vue`) || fs.existsSync(path.join(base, 'index.vue'))) return true
  return fs.existsSync(base) && fs.readdirSync(base).some(f => /^\[\.\.\..+\]\.vue$/.test(f))
}

describe('sidebar menu structure', () => {
  it('every sidebar link points at an existing page', () => {
    for (const link of allLinks()) expect(pageExists(link), link).toBe(true)
  })

  it('has unique section ids and no duplicate links', () => {
    const ids = navMenu.map(g => g.id)
    expect(new Set(ids).size).toBe(ids.length)
    const links = allLinks()
    expect(new Set(links).size).toBe(links.length)
  })

  it('keeps module gating on modular entries and their sections', () => {
    const items = navMenu.flatMap(g => g.items) as any[]
    const byLink = (l: string) => items.find(i => i.link === l)
    for (const l of ['/dashboard/tickets', '/dashboard/tickets/templates', '/dashboard/delegations', '/dashboard/personnel-groups', '/dashboard/dedications']) expect(byLink(l).requiredModule).toBe('ticketing')
    for (const l of ['/dashboard/telemetry', '/dashboard/analytics', '/dashboard/telemetry/templates', '/dashboard/telemetry/configure']) expect(byLink(l).requiredModule).toBe('telemetry')
    expect(byLink('/dashboard/inventory').requiredModule).toBe('inventory')
    expect(navMenu.find(g => g.id === 'maintenance')?.requiredModule).toBe('ticketing')
    expect(navMenu.find(g => g.id === 'monitoring')?.requiredModule).toBe('telemetry')
  })

  it('keeps RBAC capabilities and tooltips on privileged entries', () => {
    const items = navMenu.flatMap(g => g.items) as any[]
    const expected: Record<string, string> = {
      '/dashboard/users': 'canManageUsers',
      '/dashboard/organizations': 'canManageOrganizations',
      '/dashboard/security-groups': 'canManageActiveDirectory',
      '/dashboard/admin/pki': 'canManageActiveDirectory',
      '/dashboard/admin/system-settings': 'canAdministerSystem',
      '/dashboard/telemetry/templates': 'canManageEndpoints',
      '/dashboard/telemetry/configure': 'canManageEndpoints',
      '/admin/studio': 'isSystemAdmin'
    }
    for (const [link, capability] of Object.entries(expected)) {
      const item = items.find(i => i.link === link)
      expect(item.requiredCapability, link).toBe(capability)
      expect(item.requiredTooltip, link).toBeTruthy()
    }
    expect(items.find(i => i.link === '/admin/studio').hideWhenUnauthorized).toBe(true)
  })

  it('feeds the launcher with the new section names, honoring module gating', () => {
    const pages = launcherPagesFromNav(navMenu, navMenuBottom, { isModuleEnabled: m => m !== 'ticketing', can: () => true })
    expect(pages.find(p => p.route === '/dashboard/analytics')?.section).toBe('Monitoring')
    expect(pages.find(p => p.route === '/dashboard/machines')?.section).toBe('Assets')
    expect(pages.some(p => p.route === '/dashboard/delegations')).toBe(false)
    expect(pages.some(p => p.route.startsWith('/dashboard/tickets'))).toBe(false)
  })
})

describe('sidebar section collapse state', () => {
  beforeEach(() => window.localStorage.clear())

  it('parses stored ids defensively', () => {
    expect(parseCollapsedSections(null)).toEqual([])
    expect(parseCollapsedSections('not json')).toEqual([])
    expect(parseCollapsedSections('{"a":1}')).toEqual([])
    expect(parseCollapsedSections('["assets",3,"monitoring"]')).toEqual(['assets', 'monitoring'])
  })

  it('round-trips through storage and survives a throwing storage', () => {
    writeCollapsedSections(['monitoring', 'assets'])
    expect(window.localStorage.getItem(SIDEBAR_SECTIONS_STORAGE_KEY)).toBe('["assets","monitoring"]')
    expect([...readCollapsedSections()]).toEqual(['assets', 'monitoring'])
    const broken = { getItem: () => { throw new Error('blocked') }, setItem: () => { throw new Error('blocked') } }
    expect(readCollapsedSections(broken).size).toBe(0)
    expect(() => writeCollapsedSections(['x'], broken)).not.toThrow()
  })

  it('matches the current page to the section that owns it', () => {
    const overview = navMenu.find(g => g.id === 'overview')!.items
    const assets = navMenu.find(g => g.id === 'assets')!.items
    expect(sectionContainsPath(overview, '/dashboard')).toBe(true)
    expect(sectionContainsPath(overview, '/dashboard/overview')).toBe(true)
    expect(sectionContainsPath(overview, '/dashboard/machines')).toBe(false)
    expect(sectionContainsPath(assets, '/dashboard/inventory/abc-123')).toBe(true)
    expect(sectionContainsPath(assets, '/dashboard/machines/')).toBe(true)
    expect(sectionContainsPath(assets, '/dashboard/machines-old')).toBe(false)
  })
})

describe('AppSidebar collapsible sections', () => {
  beforeEach(() => window.localStorage.clear())

  const mountSidebar = () => mount(AppSidebar, {
    global: {
      stubs: {
        NuxtLink: { template: '<a><slot /></a>' },
        Icon: { template: '<span></span>' },
        Sidebar: { template: '<div><slot /></div>' },
        SidebarHeader: { template: '<div><slot /></div>' },
        SidebarContent: { template: '<div><slot /></div>' },
        SidebarFooter: { template: '<div><slot /></div>' },
        SidebarRail: { template: '<div></div>' },
        LayoutSidebarNavHeader: { template: '<div></div>' },
        LayoutSidebarNavLink: { template: '<div class="nav-link">{{ item?.title }}</div>', props: ['item'] },
        LayoutSidebarNavGroup: { template: '<div>{{ item?.title }}</div>', props: ['item'] },
        LayoutSidebarNavFooter: { template: '<div></div>' },
        LauncherTrigger: { template: '<div></div>' }
      }
    }
  })

  it('applies the stored collapse state after mount and persists toggles', async () => {
    window.localStorage.setItem(SIDEBAR_SECTIONS_STORAGE_KEY, '["monitoring"]')
    const wrapper = mountSidebar()
    await flushPromises()
    const section = (id: string) => wrapper.find(`[data-nav-section="${id}"]`)
    expect(section('monitoring').text()).not.toContain('Fleet Analytics')
    expect(section('assets').text()).toContain('Machines')

    await section('assets').find('button').trigger('click')
    await flushPromises()
    expect(section('assets').text()).not.toContain('Client PCs')
    expect(JSON.parse(window.localStorage.getItem(SIDEBAR_SECTIONS_STORAGE_KEY)!)).toEqual(['assets', 'monitoring'])

    await section('monitoring').find('button').trigger('click')
    await flushPromises()
    expect(section('monitoring').text()).toContain('Fleet Analytics')
    expect(JSON.parse(window.localStorage.getItem(SIDEBAR_SECTIONS_STORAGE_KEY)!)).toEqual(['assets'])
  })
})
