import { describe, it, expect, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'

/** The phone page a QR code opens (ui-review r10): ticket number, title and status, a readable action, no raw ids. */
vi.mock('vue-router', () => ({
  useRoute: () => ({ query: { action: 'check-in', stationId: 'NV-L1-OP030', ticketId: '21b25a48-596b-4793-a9c5-4f4c50f60221' } }),
  useRouter: () => ({ push: vi.fn() })
}))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn() }) }))
vi.mock('~/composables/useMaintenance', () => ({ useMaintenance: () => ({ qrPickup: vi.fn(), fetchTickets: vi.fn() }) }))
vi.mock('~/utils/auth-client', () => ({ authClient: { useSession: () => ref({ data: { user: { name: 'Ada Ampere' } } }) } }))

describe('mobile QR action page', () => {
  it('names the ticket and the action instead of the raw id and action key', async () => {
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('$fetch', vi.fn(async () => ({ ticket: { ticketNumber: 'TKT-000003', title: 'Bead too thin', status: 'InProgress', stationName: 'NV-L1-OP030' } })))
    const Page = (await import('~/pages/mobile/action.vue')).default
    const wrapper = mount(Page, { global: { stubs: { NuxtLink: { template: '<a><slot /></a>' } } } })
    await flushPromises()
    expect(wrapper.find('[data-testid="mobile-ticket-number"]').text()).toBe('TKT-000003')
    expect(wrapper.find('[data-testid="mobile-ticket"]').text()).toContain('Bead too thin')
    expect(wrapper.find('[data-testid="mobile-ticket"]').text()).toContain('In progress')
    expect(wrapper.find('[data-testid="mobile-action-label"]').text()).toBe('Check in at the station')
    expect(wrapper.text()).not.toContain('21b25a48-596b')
    expect(wrapper.text()).not.toContain('ISO/IEC 18004')
    vi.unstubAllGlobals()
  })
})
