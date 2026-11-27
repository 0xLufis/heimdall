import { afterEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * The incident monitor (the TV page of the ticket list) follows the language: its fixed texts, the counted badge and
 * the fallbacks it builds for tickets without a station or a technician.
 */
const tickets = ref([
  { id: 't1', ticketNumber: 'TCK-1', title: 'Conveyor jammed', description: '', status: 'Open', priority: 'Critical', isLineStop: true, lineStopDurationMinutes: 12 }
])
vi.stubGlobal('definePageMeta', () => {})
vi.mock('~/composables/useMaintenance', () => ({ useMaintenance: () => ({ tickets, fetchTickets: vi.fn(async () => {}) }) }))

const mountMonitor = async () => {
  const { default: Page } = await import('~/pages/dashboard/tickets/monitor.vue')
  const wrapper = mount(Page, { global: { stubs: { NuxtLink: { template: '<a><slot /></a>' } }, directives: { ctx: {} } } })
  await flushPromises()
  return wrapper
}

afterEach(() => useAppI18n().setLocale('en'))

describe('incident monitor language', () => {
  it('in English', async () => {
    const wrapper = await mountMonitor()
    expect(wrapper.text()).toContain('Incident monitor')
    expect(wrapper.text()).toContain('1 LINE STOP')
    expect(wrapper.text()).toContain('Unassigned / Floor Response')
    expect(wrapper.text()).toContain('Duration: 12 minutes')
    wrapper.unmount()
  })

  it('in Hungarian', async () => {
    useAppI18n().setLocale('hu')
    const wrapper = await mountMonitor()
    expect(wrapper.text()).toContain('Hibamonitor')
    expect(wrapper.text()).toContain('1 SORLEÁLLÁS')
    expect(wrapper.text()).toContain('Nincs felelős / üzemi reagálás')
    expect(wrapper.text()).toContain('Időtartam: 12 perc')
    expect(wrapper.text()).toContain('AUTOMATIKUS VÁLTÁS: BE (SORLEÁLLÁSOK)')
    expect(wrapper.text()).not.toContain('Line Stops')
    wrapper.unmount()
  })
})
