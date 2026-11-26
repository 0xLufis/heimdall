import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import { validateNewTicket, firstInvalidField } from '../../../src/frontend/web/app/utils/ticketFormValidation'

const fetchMock = vi.fn()
vi.stubGlobal('definePageMeta', vi.fn())
vi.stubGlobal('$fetch', fetchMock)

vi.mock('vue-router', () => ({
  useRouter: () => ({ push: vi.fn() }),
  useRoute: () => ({ query: {} })
}))
vi.mock('vue-sonner', () => ({ toast: { success: vi.fn(), error: vi.fn(), info: vi.fn() } }))
vi.mock('../../../src/frontend/web/app/utils/apiV1', () => ({ apiV1: vi.fn().mockResolvedValue([]) }))
vi.mock('../../../src/frontend/web/app/utils/auth-client', () => ({ authClient: { useSession: () => ({ value: null }) } }))
vi.mock('../../../src/frontend/web/app/composables/useOfflineTickets', () => ({
  useOfflineTickets: () => ({ queueOfflineTicket: vi.fn() })
}))
vi.mock('../../../src/frontend/web/app/composables/useMaintenance', () => ({
  useMaintenance: () => ({ fetchTickets: vi.fn() })
}))

const NewTicketPage = (await import('../../../src/frontend/web/app/pages/dashboard/tickets/new.vue')).default

describe('New ticket form validation (D1)', () => {
  beforeEach(() => {
    fetchMock.mockReset()
    localStorage.clear()
  })

  it('validates the station, the title and the description together', () => {
    const errors = validateNewTicket({ stationId: ' ', title: '', description: '' })
    expect(Object.keys(errors)).toEqual(['stationId', 'title', 'description'])
    expect(firstInvalidField(errors)).toBe('stationId')
    expect(validateNewTicket({ stationId: 'st-1', title: 'T', description: 'D' })).toEqual({})
    expect(firstInvalidField({ description: 'x' })).toBe('description')
  })

  it('marks every missing required field inline on an empty submit and sends nothing', async () => {
    const wrapper = mount(NewTicketPage, {
      attachTo: document.body,
      global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, QrScanner: true } }
    })
    await flushPromises()
    await wrapper.find('form').trigger('submit')
    await flushPromises()

    expect(fetchMock).not.toHaveBeenCalled()
    expect(wrapper.find('[data-testid="new-ticket-station-error"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="new-ticket-title-error"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="new-ticket-description-error"]').exists()).toBe(true)
    expect(wrapper.find('#new-ticket-station').attributes('aria-invalid')).toBe('true')
    expect(wrapper.find('#new-ticket-title').attributes('aria-invalid')).toBe('true')
    expect(wrapper.find('#new-ticket-title').attributes('aria-describedby')).toBe('new-ticket-title-error')
    expect(document.activeElement?.id).toBe('new-ticket-station')

    // Filling a field clears its error only.
    await wrapper.find('#new-ticket-title').setValue('Spindle hot')
    await flushPromises()
    expect(wrapper.find('[data-testid="new-ticket-title-error"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="new-ticket-station-error"]').exists()).toBe(true)
    wrapper.unmount()
  })

  it('does not submit without a station even when title and description are filled', async () => {
    const wrapper = mount(NewTicketPage, {
      global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, QrScanner: true } }
    })
    await flushPromises()
    await wrapper.find('#new-ticket-title').setValue('Spindle hot')
    await wrapper.find('#new-ticket-description').setValue('Axis 3 runs hot')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(fetchMock).not.toHaveBeenCalled()
    expect(wrapper.find('[data-testid="new-ticket-station-error"]').text()).toContain('station')
  })
})
