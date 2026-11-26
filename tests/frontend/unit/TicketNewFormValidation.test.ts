import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import { validateNewTicket, firstInvalidField } from '../../../src/frontend/web/app/utils/ticketFormValidation'

const fetchMock = vi.fn()
const routeState = vi.hoisted(() => ({ query: {} as Record<string, string> }))
vi.stubGlobal('definePageMeta', vi.fn())
vi.stubGlobal('$fetch', fetchMock)

vi.mock('vue-router', () => ({
  useRouter: () => ({ push: vi.fn() }),
  useRoute: () => routeState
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
const { apiV1 } = await import('../../../src/frontend/web/app/utils/apiV1')

describe('New ticket form validation (D1)', () => {
  beforeEach(() => {
    fetchMock.mockReset()
    localStorage.clear()
    routeState.query = {}
    vi.mocked(apiV1).mockReset()
    vi.mocked(apiV1).mockResolvedValue([])
  })

  it('validates the station, the title and the description together', () => {
    const errors = validateNewTicket({ stationId: ' ', title: '', description: '' })
    expect(Object.keys(errors)).toEqual(['stationId', 'title', 'description'])
    expect(firstInvalidField(errors)).toBe('stationId')
    expect(validateNewTicket({ stationId: '3a9d5c1e-7b2f-4e8a-9c6d-0f1e2d3c4b5a', title: 'T', description: 'D' })).toEqual({})
    // An identifier is not a station: the backend stores the machine id only (ui-review A1).
    expect(validateNewTicket({ stationId: 'NV-L1-OP030', title: 'T', description: 'D' }).stationId).toContain('from the list')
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

  it('sends the machine id of the station a link names by its identifier (ui-review A1)', async () => {
    const machineId = '3a9d5c1e-7b2f-4e8a-9c6d-0f1e2d3c4b5a'
    vi.mocked(apiV1).mockImplementation(async (path: string) => (path === 'Machine'
      ? [{ id: machineId, name: 'Trickle Resin Dispensing Cell', displayName: 'Trickle Resin Dispensing Cell', customIdentifier: 'NV-L1-OP030', machineType: 'Dispensing' }]
      : []) as never)
    routeState.query = { stationId: 'nv-l1-op030' }
    fetchMock.mockResolvedValue({ success: true, ticket: { id: 't-1' } })
    const wrapper = mount(NewTicketPage, {
      global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, QrScanner: true } }
    })
    await flushPromises()
    expect((wrapper.find('#new-ticket-station').element as HTMLInputElement).value).toBe('NV-L1-OP030')
    expect(wrapper.text()).toContain('Trickle Resin Dispensing Cell')
    await wrapper.find('#new-ticket-title').setValue('Nozzle clogged')
    await wrapper.find('#new-ticket-description').setValue('Resin does not flow')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledTimes(1)
    const body = fetchMock.mock.calls[0]![1].body
    expect(body.stationId).toBe(machineId)
    expect(body.stationName).toBe('Trickle Resin Dispensing Cell')
    expect(body).not.toHaveProperty('reportedByUserId')
    wrapper.unmount()
  })

  it('does not submit a station reference no registered station matches', async () => {
    vi.mocked(apiV1).mockImplementation(async (path: string) => (path === 'Machine' ? [{ id: 'a1b2c3d4-0000-4000-8000-000000000001', name: 'OP10' }] : []) as never)
    routeState.query = { stationId: 'NO-SUCH-STATION' }
    const wrapper = mount(NewTicketPage, {
      global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, QrScanner: true } }
    })
    await flushPromises()
    expect(wrapper.find('[data-testid="machine-ref-unmatched"]').text()).toContain('NO-SUCH-STATION')
    await wrapper.find('#new-ticket-title').setValue('T')
    await wrapper.find('#new-ticket-description').setValue('D')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(fetchMock).not.toHaveBeenCalled()
    expect(wrapper.find('[data-testid="new-ticket-station-error"]').exists()).toBe(true)
    wrapper.unmount()
  })
})
