import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'

/** Ticket page: hand-over to a colleague (ui-review r9 E9). */
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), toast) }))
vi.mock('vue-router', () => ({ useRoute: () => ({ params: { id: 't-1' }, query: {} }), useRouter: () => ({ push: vi.fn() }) }))
vi.mock('~/composables/useMaintenance', () => ({
  useMaintenance: () => ({ tickets: ref([]), updateStatus: vi.fn(), setPending: vi.fn(), reserveTicket: vi.fn(), qrPickup: vi.fn() })
}))
vi.mock('~/composables/usePageBreadcrumb', () => ({ usePageBreadcrumb: vi.fn() }))
vi.mock('~/utils/auth-client', () => ({ authClient: { useSession: () => ref({ data: { user: { id: 'u-ann', name: 'Ann A', role: 'technician' } } }), useActiveOrganization: () => ref({ data: null }) } }))
vi.stubGlobal('definePageMeta', vi.fn())

const TicketPage = (await import('../../../src/frontend/web/app/pages/dashboard/tickets/[id].vue')).default

const ticket = { id: 't-1', ticketNumber: 'TKT-000001', title: 'Nozzle', description: 'clogged', status: 'InProgress', priority: 'High', organizationId: 'org-a', stationId: '', createdAt: '2026-11-26T08:00:00Z', updatedAt: '2026-11-26T08:00:00Z', assignedTechnicianName: 'Ann A', comments: [], attachments: [], changeHistory: [] }

/** A stand-in for the picker that exposes its `select` as a button per candidate the query returns. */
const PickerStub = {
  props: ['queryFn', 'modelValue', 'disabled', 'allowCustom'],
  emits: ['select', 'update:modelValue'],
  data: () => ({ items: [] as Array<{ id: string, label: string }> }),
  async mounted(this: any) { if (this.queryFn) this.items = await this.queryFn('') },
  template: '<div class="picker"><button v-for="i in items" :key="i.id" type="button" :data-id="i.id" @click="$emit(\'select\', i)">{{ i.label }}</button></div>'
}

/** The confirmation as a plain element: title, and a confirm button while open. */
const ConfirmStub = {
  props: ['open', 'title', 'description', 'confirmLabel', 'confirmVariant', 'busy'],
  emits: ['confirm', 'update:open'],
  template: '<div v-if="open" class="confirm" :data-variant="confirmVariant"><p class="confirm-title">{{ title }}</p><button type="button" class="confirm-yes" @click="$emit(\'confirm\')">{{ confirmLabel }}</button><button type="button" class="confirm-no" @click="$emit(\'update:open\', false)">Cancel</button></div>'
}

describe('ticket hand-over (E9)', () => {
  let calls: Array<{ url: string, opts: any }>
  beforeEach(() => {
    calls = []
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      calls.push({ url, opts })
      if (url === '/api/v1/Technician/candidates') return [{ id: 'u-cid', name: 'Cid C', role: 'technician' }]
      if (url === '/api/tickets/t-1' && opts.method === 'PATCH') return { success: true }
      if (url === '/api/tickets/t-1') return { ticket }
      return {}
    }))
  })
  afterEach(() => { vi.unstubAllGlobals(); toast.error.mockClear(); toast.success.mockClear() })

  const mountPage = async () => {
    const wrapper = mount(TicketPage, {
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' },
          ClientOnly: { template: '<div><slot /></div>' },
          TicketEscalationPanel: true,
          TicketLinkedTasksPanel: true,
          MentionedInTasksPanel: true,
          TicketServiceLog: true,
          TicketErrorDefinitionCard: true,
          DynamicUiExtensions: true,
          MentionTextarea: true,
          SearchableTargetCombobox: PickerStub,
          ConfirmActionDialog: ConfirmStub
        }
      }
    })
    await flushPromises()
    return wrapper
  }

  it('hands the ticket to a colleague by name and user id, then reloads it', async () => {
    const wrapper = await mountPage()
    const handover = wrapper.find('[data-testid="ticket-handover"]')
    expect(handover.exists()).toBe(true)
    await handover.find('[data-id="u-cid"]').trigger('click')
    await flushPromises()
    // Picking a name only asks (r10: a mis-tap handed the ticket away): nothing is sent before the confirmation.
    expect(calls.some(c => c.opts.method === 'PATCH')).toBe(false)
    expect(wrapper.find('.confirm-title').text()).toBe('Hand TKT-000001 over to Cid C?')
    expect(wrapper.find('.confirm').attributes('data-variant')).toBe('default')
    await wrapper.find('.confirm-yes').trigger('click')
    await flushPromises()
    const patch = calls.find(c => c.url === '/api/tickets/t-1' && c.opts.method === 'PATCH')!
    expect(patch.opts.body).toMatchObject({ assignedTechnicianName: 'Cid C', assignedTechnicianId: 'u-cid' })
    expect(toast.success).toHaveBeenCalledWith('Handed over to Cid C')
    expect(calls.filter(c => c.url === '/api/tickets/t-1' && !c.opts.method).length).toBeGreaterThanOrEqual(2)
  })

  it('sends nothing when the hand-over is cancelled', async () => {
    const wrapper = await mountPage()
    await wrapper.find('[data-testid="ticket-handover"] [data-id="u-cid"]').trigger('click')
    await flushPromises()
    await wrapper.find('.confirm-no').trigger('click')
    await flushPromises()
    expect(wrapper.find('.confirm').exists()).toBe(false)
    expect(calls.some(c => c.opts.method === 'PATCH')).toBe(false)
  })

  it("shows the server's refusal", async () => {
    const wrapper = await mountPage()
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      if (opts.method === 'PATCH') throw Object.assign(new Error('400'), { statusCode: 400, data: { statusMessage: "assignedTo 'Cid C' is not a known user of the ticket's organisation." } })
      if (url === '/api/tickets/t-1') return { ticket }
      return []
    }))
    await wrapper.find('[data-testid="ticket-handover"] [data-id="u-cid"]').trigger('click')
    await flushPromises()
    await wrapper.find('.confirm-yes').trigger('click')
    await flushPromises()
    expect(toast.error).toHaveBeenCalledWith("assignedTo 'Cid C' is not a known user of the ticket's organisation.")
  })
})

describe('ticket page: a shared ticket is read-only for organisation users', () => {
  afterEach(() => vi.unstubAllGlobals())
  it('shows the notice and leaves out actions, hand-over and the note box', async () => {
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => (url === '/api/tickets/t-1' ? { ticket: { ...ticket, organizationId: null } } : [])))
    const wrapper = mount(TicketPage, {
      global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, ClientOnly: { template: '<div><slot /></div>' }, TicketEscalationPanel: true, TicketLinkedTasksPanel: true, MentionedInTasksPanel: true, TicketServiceLog: true, TicketErrorDefinitionCard: true, DynamicUiExtensions: true, MentionTextarea: true } }
    })
    await flushPromises()
    expect(wrapper.find('[data-testid="read-only-notice"]').text()).toContain('Shared ticket (no organisation)')
    for (const id of ['ticket-actions', 'ticket-handover', 'ticket-comment-box']) expect(wrapper.find(`[data-testid="${id}"]`).exists()).toBe(false)
    expect(wrapper.html()).toMatch(/<ticket-linked-tasks-panel-stub[^>]*readonly=""/) // boolean attribute: present = true
  })
})
