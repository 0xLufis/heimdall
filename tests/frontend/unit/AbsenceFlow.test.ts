import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import DelegationsManager from '../../../src/frontend/web/app/components/tickets/DelegationsManager.vue'
import { calendarDayOf } from '../../../src/frontend/web/app/utils/absences'

// Shift attendance as a manager of an organisation (ui-review A3): mark, edit, end and remove absences.
vi.stubGlobal('useAuthSession', () => ({
  user: { value: { id: 'u-mgr', name: 'Mia Manager', email: 'mia@example.test' } },
  userRole: { value: 'manager' },
  dedicationTier: { value: 'manager' },
  simulatedPersona: { value: null },
  setSimulatedPersona: vi.fn(),
  clearSimulatedPersona: vi.fn()
}))

const DAY = 86_400_000
const iso = (offsetDays: number) => new Date(Date.now() + offsetDays * DAY).toISOString()

describe('Shift attendance absences (ui-review A3)', () => {
  let absences: any[]
  let calls: Array<{ url: string, opts: any }>
  let refuse: unknown

  beforeEach(() => {
    calls = []
    refuse = null
    absences = [
      // Otto: an absence that ended two days ago, still stored.
      { id: 'abs-otto', technicianId: 'u-otto', technicianName: 'Otto Ohm', reason: 'Training', active: true, organizationId: 'org-1', startDate: iso(-9), endDate: iso(-2) },
      // Nils: absent now.
      { id: 'abs-nils', technicianId: 'u-nils', technicianName: 'Nils Newton', reason: 'Sick', active: true, organizationId: 'org-1', startDate: iso(-1), endDate: iso(3), backupTechnicianId: 'u-vera', backupTechnicianName: 'Vera Volt' }
    ]
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      calls.push({ url, opts })
      if (opts.method && opts.method !== 'GET') {
        if (refuse) throw refuse
        return {}
      }
      if (url === '/api/v1/Technician/absences') return absences
      if (url === '/api/v1/Technician/candidates') return [
        { id: 'u-vera', name: 'Vera Volt', role: 'technician' },
        { id: 'u-otto', name: 'Otto Ohm', role: 'technician' },
        { id: 'u-nils', name: 'Nils Newton', role: 'technician' }
      ]
      return []
    }))
  })
  afterEach(() => vi.unstubAllGlobals())

  const slot = { template: '<div><slot /></div>' }
  const mountPage = async () => {
    const wrapper = mount(DelegationsManager, {
      props: { isModal: false },
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' },
          SearchableTargetCombobox: { template: '<div />' },
          DatePicker: { props: ['disabled'], template: '<div class="date-picker" :data-disabled="disabled" />' },
          // The form is a dialog (r10): rendered in place while open.
          Dialog: { props: ['open'], template: '<div v-if="open" class="dialog"><slot /></div>' },
          DialogContent: { template: '<div data-testid="absence-dialog"><slot /></div>' },
          DialogHeader: slot,
          DialogTitle: slot,
          DialogDescription: slot,
          DialogFooter: slot,
          ConfirmActionDialog: {
            props: ['open', 'title', 'description', 'confirmLabel', 'busy'],
            emits: ['confirm', 'update:open'],
            template: '<div v-if="open" class="confirm"><p class="confirm-title">{{ title }}</p><button type="button" class="confirm-yes" @click="$emit(\'confirm\')">{{ confirmLabel }}</button></div>'
          }
        }
      }
    })
    await flushPromises()
    return wrapper
  }
  const row = (wrapper: any, name: string) => wrapper.findAll('tbody tr').find((tr: any) => tr.text().includes(name))!

  it('shows an ended absence as available, with its note and a Remove action', async () => {
    const wrapper = await mountPage()
    const otto = row(wrapper, 'Otto Ohm')
    expect(otto.findAll('td')[1]!.text()).toBe('Available')
    expect(otto.find('[data-testid="absence-end"]').exists()).toBe(false)
    expect(otto.find('[data-testid="absence-note"]').text()).toContain('ended')
    expect(otto.find('[data-testid="absence-mark"]').exists()).toBe(true)
    await otto.find('[data-testid="absence-remove"]').trigger('click')
    await flushPromises()
    // Removal asks first (r10), naming the person; nothing is deleted before the confirmation.
    expect(calls.some(c => c.opts.method === 'DELETE')).toBe(false)
    expect(wrapper.find('.confirm-title').text()).toBe('Remove the absence of Otto Ohm?')
    await wrapper.find('.confirm-yes').trigger('click')
    await flushPromises()
    expect(calls.some(c => c.url === '/api/v1/Technician/absences/abs-otto' && c.opts.method === 'DELETE')).toBe(true)
  })

  it('records an absence by user id with the end of the chosen last day', async () => {
    const wrapper = await mountPage()
    await row(wrapper, 'Vera Volt').find('[data-testid="absence-mark"]').trigger('click')
    const vm = wrapper.vm as any
    vm.absenceForm.reason = 'Vacation'
    vm.absenceForm.endDate = '2099-12-03'
    await wrapper.vm.$nextTick()
    await wrapper.find('[data-testid="absence-submit"]').trigger('click')
    await flushPromises()
    const post = calls.find(c => c.url === '/api/v1/Technician/absences' && c.opts.method === 'POST')!
    expect(post.opts.body).toMatchObject({ technicianId: 'u-vera', reason: 'Vacation', active: true })
    expect(post.opts.body.endDate).toMatch(/Z$/)
    expect(calendarDayOf(post.opts.body.endDate)).toBe('2099-12-03')
    expect(post.opts.body).not.toHaveProperty('markedBy')
    // The first day defaults to today, sent as "from now on".
    expect(Math.abs(Date.parse(post.opts.body.startDate) - Date.now())).toBeLessThan(60_000)
  })

  it('records a planned absence from its first day, and refuses a last day before the first (r10)', async () => {
    const wrapper = await mountPage()
    await row(wrapper, 'Vera Volt').find('[data-testid="absence-mark"]').trigger('click')
    expect(wrapper.find('[data-testid="absence-dialog"]').exists()).toBe(true)
    const vm = wrapper.vm as any
    vm.absenceForm.reason = 'Vacation'
    vm.absenceForm.startDate = '2099-12-10'
    vm.absenceForm.endDate = '2099-12-03'
    await wrapper.vm.$nextTick()
    await wrapper.find('[data-testid="absence-submit"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="absence-error"]').text()).toContain('cannot be before the first day')
    expect(calls.some(c => c.opts.method === 'POST')).toBe(false)
    vm.absenceForm.endDate = '2099-12-14'
    await wrapper.vm.$nextTick()
    await wrapper.find('[data-testid="absence-submit"]').trigger('click')
    await flushPromises()
    const post = calls.find(c => c.url === '/api/v1/Technician/absences' && c.opts.method === 'POST')!
    // UTC instants: the backend refuses other offsets (r10: 500 for +01:00).
    expect(post.opts.body.startDate).toMatch(/Z$/)
    expect(calendarDayOf(post.opts.body.startDate)).toBe('2099-12-10')
    expect(calendarDayOf(post.opts.body.endDate)).toBe('2099-12-14')
    expect(wrapper.find('[data-testid="absence-dialog"]').exists()).toBe(false)
  })

  it('says why a shared absence offers no actions', async () => {
    absences.push({ id: 'abs-vera', technicianId: 'u-vera', technicianName: 'Vera Volt', reason: 'Vacation', active: true, organizationId: null, startDate: iso(2), endDate: iso(5) })
    const wrapper = await mountPage()
    const vera = row(wrapper, 'Vera Volt')
    expect(vera.find('[data-testid="absence-shared"]').text()).toBe('Shared record, read-only')
    expect(vera.find('[data-testid="absence-edit"]').exists()).toBe(false)
  })

  it('edits and ends a current absence through PUT, keeping its person and start', async () => {
    const wrapper = await mountPage()
    const nils = row(wrapper, 'Nils Newton')
    expect(nils.text()).toContain('Absent')
    expect(nils.text()).toContain('Vera Volt')
    await nils.find('[data-testid="absence-end"]').trigger('click')
    await flushPromises()
    const put = calls.find(c => c.url === '/api/v1/Technician/absences/abs-nils' && c.opts.method === 'PUT')!
    expect(put.opts.body).toMatchObject({ technicianId: 'u-nils', reason: 'Sick', startDate: absences[1].startDate, backupTechnicianId: 'u-vera' })
    expect(Date.parse(put.opts.body.endDate)).toBeLessThanOrEqual(Date.now())

    await row(wrapper, 'Nils Newton').find('[data-testid="absence-edit"]').trigger('click')
    const vm = wrapper.vm as any
    expect(vm.absenceForm.reason).toBe('Sick')
    // A current absence keeps its first day: the picker is locked.
    expect(wrapper.find('[data-testid="absence-start"] .date-picker').attributes('data-disabled')).toBe('true')
    expect(vm.absenceForm.backupTechnicianId).toBe('u-vera')
  })

  it("shows the server's refusal", async () => {
    refuse = Object.assign(new Error('403'), { statusCode: 403, data: { code: 4, message: 'You may not mark Vera Volt absent.' } })
    const wrapper = await mountPage()
    await row(wrapper, 'Vera Volt').find('[data-testid="absence-mark"]').trigger('click')
    const vm = wrapper.vm as any
    vm.absenceForm.reason = 'Sick'
    vm.absenceForm.endDate = '2099-12-03'
    await wrapper.vm.$nextTick()
    await wrapper.find('[data-testid="absence-submit"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="absence-error"]').text()).toContain('You may not mark Vera Volt absent.')
  })
})
