import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import { formatUtcOffset, ianaTimeZones, timeZoneLabel, timeZoneSelectOptions, utcOffsetMinutes } from '~/utils/timeZones'
import { irregularDayHours } from '~/utils/escalationMatrix'
import TimeZoneSelect from '~/components/common/TimeZoneSelect.vue'
import TicketTrendChart from '~/components/dashboard/TicketTrendChart.vue'
import LuaScheduleEditor from '~/components/lua/LuaScheduleEditor.vue'

/**
 * Organisation time zone in the UI (backend 79e2b36): the picker over the IANA list with current
 * offsets, organisation create / edit and facts, and the labels of the day buckets that follow it.
 */
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  const { ref: vueRef } = await import('vue')
  return { ...actual, useAuthSession: () => ({ userRole: vueRef('system_admin'), user: vueRef({ id: 'u', name: 'Admin' }) }) }
})
vi.mock('~/components/common/RbacButton.vue', () => ({
  default: defineComponent({
    name: 'RbacButton', props: ['hasPermission', 'tooltip'], inheritAttrs: false,
    setup: (p, { slots, attrs }) => () => h('button', { ...attrs, type: 'button', disabled: !p.hasPermission }, slots.default?.())
  })
}))

const WINTER = Date.UTC(2026, 0, 15, 12)
const SUMMER = Date.UTC(2026, 6, 15, 12)

describe('time zone helpers', () => {
  it('lists the IANA zones with UTC first and keeps an unlisted current zone', () => {
    const zones = ianaTimeZones()
    expect(zones[0]).toBe('UTC')
    expect(zones).toContain('Europe/Berlin')
    expect(zones.filter(z => z === 'UTC')).toHaveLength(1)
    expect(ianaTimeZones('Mars/Olympus')[0]).toBe('Mars/Olympus')
  })

  it('computes the offset at the given instant, daylight saving included', () => {
    expect(utcOffsetMinutes('UTC', WINTER)).toBe(0)
    expect(utcOffsetMinutes('Europe/Berlin', WINTER)).toBe(60)
    expect(utcOffsetMinutes('Europe/Berlin', SUMMER)).toBe(120)
    expect(utcOffsetMinutes('America/Chicago', WINTER)).toBe(-360)
    expect(utcOffsetMinutes('Asia/Kolkata', WINTER)).toBe(330)
    expect(utcOffsetMinutes('Not/AZone', WINTER)).toBeNull()
  })

  it('formats offsets and zone labels', () => {
    expect(formatUtcOffset(0)).toBe('UTC±00:00')
    expect(formatUtcOffset(330)).toBe('UTC+05:30')
    expect(formatUtcOffset(-360)).toBe('UTC-06:00')
    expect(formatUtcOffset(null)).toBe('')
    expect(timeZoneLabel('Europe/Berlin', SUMMER)).toBe('Europe/Berlin (UTC+02:00)')
    expect(timeZoneLabel('America/New_York', WINTER)).toBe('America/New York (UTC-05:00)')
    expect(timeZoneLabel(null)).toBe('UTC')
    expect(timeZoneLabel('UTC')).toBe('UTC')
  })

  it('offers every zone to the combobox with its current offset as the second line', () => {
    const options = timeZoneSelectOptions('Europe/Budapest', WINTER)
    expect(options.length).toBeGreaterThan(100)
    expect(options.find(o => o.id === 'Europe/Budapest')).toEqual({ id: 'Europe/Budapest', label: 'Europe/Budapest', sublabel: 'UTC+01:00' })
    expect(options.find(o => o.id === 'America/Los_Angeles')?.label).toBe('America/Los Angeles')
  })

  it('names timeline days that are not 24 hours long', () => {
    expect(irregularDayHours({ start: '2026-03-28T23:00:00Z', end: '2026-03-29T22:00:00Z' })).toBe(23)
    expect(irregularDayHours({ start: '2026-10-24T22:00:00Z', end: '2026-10-25T23:00:00Z' })).toBe(25)
    expect(irregularDayHours({ start: '2026-11-15T23:00:00Z', end: '2026-11-16T23:00:00Z' })).toBeNull()
    expect(irregularDayHours({})).toBeNull()
  })
})

describe('TimeZoneSelect', () => {
  it('shows the chosen zone and offers the viewer\'s own', async () => {
    const wrapper = mount(TimeZoneSelect, { props: { modelValue: 'Asia/Tokyo' } })
    expect(wrapper.get('[data-testid="time-zone-select"]').text()).toBe('Asia/Tokyo')
    const mine = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
    if (mine !== 'Asia/Tokyo') {
      await wrapper.get('[data-testid="time-zone-use-mine"]').trigger('click')
      expect(wrapper.emitted('update:modelValue')![0]).toEqual([mine])
    }
    await wrapper.setProps({ disabled: true })
    expect(wrapper.find('[data-testid="time-zone-use-mine"]').exists()).toBe(false)
  })
})

describe('day buckets say which zone they use', () => {
  it('ticket trend: the organisation zone with its offset, UTC without one', () => {
    const days = [{ date: '2026-11-15', opened: 2, resolved: 1 }, { date: '2026-11-16', opened: 1, resolved: 3 }]
    const zoned = mount(TicketTrendChart, { props: { days, timeZone: 'Europe/Budapest' } })
    expect(zoned.get('[data-testid="trend-zone"]').text()).toMatch(/days in Europe\/Budapest \(UTC\+0[12]:00\)/)
    expect(zoned.get('svg').attributes('aria-label')).toContain('Europe/Budapest')
    const plain = mount(TicketTrendChart, { props: { days } })
    expect(plain.get('[data-testid="trend-zone"]').text()).toBe('Tickets per day · days in UTC')
  })
})

describe('organisation pages', () => {
  const orgs = [
    { id: 'org-1', name: 'Line 01', slug: 'line-01', memberCount: 2, timeZone: 'Europe/Budapest', canManage: true, canDelete: true },
    { id: 'org-2', name: 'Line 02', slug: 'line-02', memberCount: 1, canManage: true, canDelete: false }
  ]
  let fetchMock: ReturnType<typeof vi.fn>
  const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (p, { slots }) => () => h('a', { href: String(p.to) }, slots.default?.()) })

  const mountAt = async (load: () => Promise<any>, start: string) => {
    const router = createRouter({ history: createMemoryHistory(), routes: [
      { path: '/dashboard/organizations/:id', component: { render: () => null } },
      { path: '/:pathMatch(.*)*', component: { render: () => null } }
    ] })
    await router.push(start)
    await router.isReady()
    const wrapper = mount((await load()).default, { global: { plugins: [router], stubs: { NuxtLink, Icon: true } }, attachTo: document.body })
    await flushPromises()
    return wrapper
  }

  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('useHead', vi.fn())
    fetchMock = vi.fn((url: string, options?: any) => {
      if (url === '/api/organizations' && !options?.method) return Promise.resolve({ success: true, canCreate: true, organizations: orgs })
      if (/\/members$/.test(url)) return Promise.resolve({ success: true, members: [] })
      return Promise.resolve({ success: true })
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => { document.body.innerHTML = '' })

  it('shows the zone among the facts (UTC for an organisation that has not chosen one)', async () => {
    const chosen = await mountAt(() => import('~/pages/dashboard/organizations/[id].vue'), '/dashboard/organizations/org-1')
    expect(chosen.get('[data-testid="organization-facts"]').text()).toMatch(/Time zone\s*Europe\/Budapest \(UTC\+0[12]:00\)/)
    chosen.unmount()
    const unset = await mountAt(() => import('~/pages/dashboard/organizations/[id].vue'), '/dashboard/organizations/org-2')
    expect(unset.get('[data-testid="organization-facts"]').text()).toMatch(/Time zone\s*UTC/)
    unset.unmount()
  })

  it('edit sends only what changed: the zone alone, then nothing', async () => {
    const wrapper = await mountAt(() => import('~/pages/dashboard/organizations/[id].vue'), '/dashboard/organizations/org-1')
    await wrapper.get('[data-testid="organization-rename"]').trigger('click')
    const form = wrapper.get('[data-testid="organization-rename-form"]')
    expect(form.get('[data-testid="time-zone-select"]').text()).toBe('Europe/Budapest')
    form.findComponent(TimeZoneSelect).vm.$emit('update:modelValue', 'America/Chicago')
    await flushPromises()
    await form.trigger('submit')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/organizations/org-1', { method: 'PATCH', body: { timeZone: 'America/Chicago' } })

    const patches = () => fetchMock.mock.calls.filter(([, o]) => o?.method === 'PATCH').length
    const before = patches()
    await wrapper.get('[data-testid="organization-rename"]').trigger('click')
    await wrapper.get('[data-testid="organization-rename-form"]').trigger('submit')
    await flushPromises()
    expect(patches()).toBe(before)
    wrapper.unmount()
  })

  it('the list shows each zone and create sends the chosen one', async () => {
    const wrapper = await mountAt(() => import('~/pages/dashboard/organizations/index.vue'), '/dashboard/organizations')
    const table = wrapper.get('[data-testid="organizations-table"]').text()
    expect(table).toMatch(/Europe\/Budapest \(UTC\+0[12]:00\)/)
    await wrapper.findAll('button').find(b => b.text().includes('Create Organization'))!.trigger('click')
    await flushPromises()
    // The form lives in the shared Sheet, teleported to <body>.
    const name = document.body.querySelector<HTMLInputElement>('#org-form-name')!
    name.value = 'Paint Shop'
    name.dispatchEvent(new Event('input'))
    wrapper.findComponent(TimeZoneSelect).vm.$emit('update:modelValue', 'Europe/Berlin')
    await flushPromises()
    document.body.querySelector('[data-testid="organization-sheet"] form')!.dispatchEvent(new Event('submit'))
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/organizations', { method: 'POST', body: { name: 'Paint Shop', slug: 'paint-shop', timeZone: 'Europe/Berlin' } })
    wrapper.unmount()
  })

  it('the create sheet is a dialog that Escape closes', async () => {
    const wrapper = await mountAt(() => import('~/pages/dashboard/organizations/index.vue'), '/dashboard/organizations')
    await wrapper.findAll('button').find(b => b.text().includes('Create Organization'))!.trigger('click')
    await flushPromises()
    const sheet = document.body.querySelector<HTMLElement>('[data-testid="organization-sheet"]')!
    expect(sheet.getAttribute('role')).toBe('dialog')
    expect(sheet.getAttribute('aria-labelledby')).toBeTruthy()
    sheet.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flushPromises()
    await new Promise(r => setTimeout(r, 350))
    expect(document.body.querySelector('[data-testid="organization-sheet"]')).toBeNull()
    wrapper.unmount()
  })
})

describe('Lua schedule editor: the organisation default zone', () => {
  const base = {
    scriptId: 's1', scriptName: 'Nightly', scriptScheduled: true, scriptActive: true, enabled: true, kind: 'Cron', cronExpression: '0 * * * *', intervalSeconds: null,
    timeoutSeconds: 30, maxTimeoutSeconds: 300, missedRunPolicy: 'Skip', targetStationIds: [], targetMachineGroupIds: [], running: false
  }
  afterEach(() => vi.unstubAllGlobals())
  const editor = async (schedule: Record<string, unknown>) => {
    vi.stubGlobal('$fetch', vi.fn((url: string) => url.endsWith('/schedules/preview') ? Promise.resolve({ timeZone: 'UTC', nextRuns: [] }) : Promise.resolve({ ...base, ...schedule })))
    const wrapper = mount(LuaScheduleEditor, { props: { scriptId: 's1', canEdit: true } })
    await flushPromises()
    return wrapper
  }

  it('a script without a schedule starts from its organisation\'s zone and says so', async () => {
    const wrapper = await editor({ configured: false, timeZone: 'UTC', defaultTimeZone: 'Europe/Budapest' })
    expect(wrapper.get('[data-testid="schedule-timezone"]').text()).toBe('Europe/Budapest')
    expect(wrapper.get('[data-testid="schedule-default-zone"]').text()).toMatch(/This is the organisation's time zone, Europe\/Budapest/)
  })

  it('a schedule with its own zone keeps it and names the default beside it', async () => {
    const wrapper = await editor({ configured: true, timeZone: 'Asia/Tokyo', defaultTimeZone: 'Europe/Budapest' })
    expect(wrapper.get('[data-testid="schedule-timezone"]').text()).toBe('Asia/Tokyo')
    const note = wrapper.get('[data-testid="schedule-default-zone"]')
    expect(note.text()).toMatch(/The organisation's time zone is Europe\/Budapest/)
    await note.get('button').trigger('click')
    expect(wrapper.get('[data-testid="schedule-timezone"]').text()).toBe('Europe/Budapest')
  })
})
