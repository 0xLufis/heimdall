import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { computed, ref } from 'vue'
import { emptyListCopy, NO_MEMBERSHIP_MESSAGE } from '~/utils/firstRun'

/**
 * UI review r10, B6 first run: an empty list says "no match" only when a filter is set and otherwise what to do next;
 * a user without an organisation is told how to get one; the sidebar switcher lists the user's real organisations
 * (it was the shadcn sample "Heimdall ⌘1 / Add team").
 */
const session = vi.hoisted(() => ({ org: null as null | { id: string; name: string }, role: 'technician' }))
const switchOrganization = vi.hoisted(() => vi.fn(async () => {}))
vi.mock('~/composables/useAuthSession', () => ({
  useAuthSession: () => ({
    activeOrg: computed(() => session.org),
    userRole: computed(() => session.role),
    switchOrganization,
    isSwitchingOrg: ref(false)
  })
}))
const orgList = vi.hoisted(() => ({ value: { data: [] as Array<{ id: string; name: string }>, error: null as unknown } }))
vi.mock('~/utils/auth-client', () => ({ authClient: { organization: { list: vi.fn(async () => orgList.value) } } }))
vi.mock('~/components/ui/sidebar', () => ({ useSidebar: () => ({ isMobile: ref(false) }) }))

beforeEach(() => {
  session.org = null
  session.role = 'technician'
  orgList.value = { data: [], error: null }
  switchOrganization.mockClear()
})

describe('emptyListCopy', () => {
  const base = { noun: 'stations', nextStep: 'Pin a station on the plant map.' }
  it('filter wording only with a filter', () => {
    expect(emptyListCopy({ ...base, hasFilters: true, hasOrganization: true })).toMatchObject({ reason: 'filtered', title: 'No stations match the current filters.' })
    expect(emptyListCopy({ ...base, hasFilters: false, hasOrganization: true })).toEqual({ reason: 'empty', title: 'No stations yet.', description: 'Pin a station on the plant map.' })
  })
  it('a user without an organisation is told how to get one', () => {
    expect(emptyListCopy({ ...base, hasFilters: false, hasOrganization: false })).toMatchObject({ reason: 'no-organisation', description: NO_MEMBERSHIP_MESSAGE })
  })
})

describe('ListEmptyState', () => {
  const mountIt = async (props: Record<string, unknown>) => {
    const { default: ListEmptyState } = await import('~/components/common/ListEmptyState.vue')
    return mount(ListEmptyState, { props: { noun: 'stations', nextStep: 'Pin a station.', ...props }, slots: { default: '<a data-testid="next">Open the plant map</a>', filtered: '<button data-testid="clear">Clear</button>' } })
  }
  it('empty organisation: next step with the page action', async () => {
    session.org = { id: 'org-1', name: 'Empty Plant' }
    const w = await mountIt({})
    expect(w.text()).toContain('No stations yet.')
    expect(w.find('[data-testid="next"]').exists()).toBe(true)
  })
  it('no organisation: the membership sentence, no action', async () => {
    const w = await mountIt({})
    expect(w.text()).toContain(NO_MEMBERSHIP_MESSAGE)
    expect(w.find('[data-testid="next"]').exists()).toBe(false)
  })
  it('a filter: no-match wording and the clear action', async () => {
    session.org = { id: 'org-1', name: 'Empty Plant' }
    const w = await mountIt({ hasFilters: true })
    expect(w.text()).toContain('No stations match the current filters.')
    expect(w.find('[data-testid="clear"]').exists()).toBe(true)
  })
})

describe('organisation switcher', () => {
  const pass = { template: '<div><slot /></div>' }
  const stubs = {
    SidebarMenu: pass, SidebarMenuItem: pass, SidebarMenuButton: { template: '<button v-bind="$attrs"><slot /></button>' },
    DropdownMenu: pass, DropdownMenuTrigger: pass, DropdownMenuContent: pass, DropdownMenuLabel: pass, DropdownMenuSeparator: pass,
    DropdownMenuItem: { emits: ['select'], template: '<div v-bind="$attrs" @click="$emit(\'select\')"><slot /></div>' },
    Icon: true, NuxtLink: { props: ['to'], template: '<a :href="to" v-bind="$attrs"><slot /></a>' }
  }
  const mountIt = async () => {
    const { default: SidebarNavHeader } = await import('~/components/layout/SidebarNavHeader.vue')
    const w = mount(SidebarNavHeader, { global: { stubs } })
    await flushPromises()
    return w
  }

  it('lists the user\'s organisations, marks the active one, and has no sample "Add team"', async () => {
    orgList.value = { data: [{ id: 'org-b', name: 'Plant B' }, { id: 'org-a', name: 'Plant A' }], error: null }
    session.org = { id: 'org-a', name: 'Plant A' }
    const w = await mountIt()
    expect(w.get('[data-testid="org-switcher-active"]').text()).toBe('Plant A')
    expect(w.findAll('[data-testid^="org-switcher-item-"]').map(i => i.text())).toEqual(['Plant A', 'Plant B'])
    expect(w.get('[data-testid="org-switcher-item-org-a"]').attributes('aria-current')).toBe('true')
    expect(w.text()).not.toContain('Add team')
    expect(w.text()).not.toContain('⌘1')
    expect(w.get('[data-testid="org-switcher-directory"]').attributes('href')).toBe('/dashboard/organizations')
  })

  it('switches through switchOrganization; the active one is not switched again', async () => {
    orgList.value = { data: [{ id: 'org-a', name: 'Plant A' }, { id: 'org-b', name: 'Plant B' }], error: null }
    session.org = { id: 'org-a', name: 'Plant A' }
    const reload = vi.fn()
    vi.stubGlobal('location', { ...window.location, reload })
    try {
      const w = await mountIt()
      await w.get('[data-testid="org-switcher-item-org-a"]').trigger('click')
      expect(switchOrganization).not.toHaveBeenCalled()
      await w.get('[data-testid="org-switcher-item-org-b"]').trigger('click')
      await flushPromises()
      expect(switchOrganization).toHaveBeenCalledWith('org-b')
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it('a user without an organisation is told how to get one', async () => {
    const w = await mountIt()
    expect(w.get('[data-testid="org-switcher-active"]').text()).toBe('No organisation')
    expect(w.get('[data-testid="org-switcher-none"]').text()).toBe(NO_MEMBERSHIP_MESSAGE)
  })
})
