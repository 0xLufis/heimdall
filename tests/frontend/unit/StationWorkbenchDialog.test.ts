import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import { ref, nextTick } from 'vue'

vi.stubGlobal('useAuthSession', () => ({
  user: { value: { id: 'usr-1', name: 'Admin' } },
  userRole: { value: 'system_admin' },
  dedicationTier: { value: 'manager' },
  simulatedPersona: { value: null }
}))

import StationDetailWorkbench from '~/components/machines/StationDetailWorkbench.vue'

const machine = { id: 'm-1', name: 'Laser Cell', customIdentifier: 'LSR-01', machineType: 'Laser', status: 'Active' }
let fetchMock: ReturnType<typeof vi.fn>
const calls = (part: string) => fetchMock.mock.calls.filter(([url]) => String(url).includes(part)).length

beforeEach(() => {
  const states = new Map<string, any>()
  vi.stubGlobal('useState', (key: string, init?: () => any) => {
    if (!states.has(key)) states.set(key, ref(init ? init() : undefined))
    return states.get(key)
  })
  fetchMock = vi.fn(async (url: string) => {
    if (url === '/api/users') return { success: true, users: [] }
    if (url === '/api/v1/Delegation/groups') return []
    if (String(url).includes('station-tree')) return { controllers: [] }
    if (String(url).includes('/dedications')) return { directDedications: [], technologies: [] }
    return []
  })
  vi.stubGlobal('$fetch', fetchMock)
})

describe('StationDetailWorkbench', () => {
  it('is a modal dialog labelled by its title', async () => {
    const wrapper = mount(StationDetailWorkbench, { props: { open: true, machine }, attachTo: document.body })
    await flushPromises()
    const panel = wrapper.find('[role="dialog"]')
    expect(panel.attributes('aria-modal')).toBe('true')
    const title = wrapper.find(`#${panel.attributes('aria-labelledby')}`)
    expect(title.text()).toContain('Laser Cell')
    // Focus moves into the panel (the close button) when it opens.
    expect(document.activeElement?.getAttribute('aria-label')).toBe('Close workbench')
    wrapper.unmount()
  })

  it('closes on Escape', async () => {
    const wrapper = mount(StationDetailWorkbench, { props: { open: true, machine } })
    await flushPromises()
    await wrapper.find('[role="dialog"]').trigger('keydown', { key: 'Escape' })
    expect(wrapper.emitted('update:open')?.[0]).toEqual([false])
  })

  it('keeps Tab focus inside the panel', async () => {
    const wrapper = mount(StationDetailWorkbench, { props: { open: true, machine }, attachTo: document.body })
    await flushPromises()
    const panel = wrapper.find('[role="dialog"]').element as HTMLElement
    const focusables = Array.from(panel.querySelectorAll<HTMLElement>('button:not([disabled])'))
    focusables[focusables.length - 1]!.focus()
    await wrapper.find('[role="dialog"]').trigger('keydown', { key: 'Tab' })
    expect(panel.contains(document.activeElement)).toBe(true)
    wrapper.unmount()
  })

  it('loads the topology once per opening and dedications only on their tab', async () => {
    const wrapper = mount(StationDetailWorkbench, { props: { open: false, machine: null } })
    // Opening on a station sets both props in the same tick (the old open / machine watchers both loaded).
    await wrapper.setProps({ open: true, machine })
    await flushPromises()
    expect(calls('station-tree')).toBe(1)
    expect(calls('/api/users')).toBe(0)
    expect(calls('/dedications')).toBe(0)

    // A re-created machine object for the same station does not reload.
    await wrapper.setProps({ machine: { ...machine } })
    await flushPromises()
    expect(calls('station-tree')).toBe(1)

    const tab = wrapper.findAll('button').find(b => b.text().includes('Dedications'))!
    await tab.trigger('click')
    await flushPromises()
    expect(calls('/dedications')).toBe(1)
    expect(calls('/api/users')).toBe(1)
    expect(calls('/api/v1/Delegation/groups')).toBe(1)

    // Switching tabs back and forth does not refetch.
    await wrapper.findAll('button').find(b => b.text().includes('Tree') || b.text().includes('Topology'))?.trigger('click')
    await tab.trigger('click')
    await flushPromises()
    expect(calls('/dedications')).toBe(1)
    await nextTick()
  })
})
