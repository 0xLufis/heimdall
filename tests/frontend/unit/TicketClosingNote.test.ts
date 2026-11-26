import { describe, it, expect, vi, beforeEach, beforeAll } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'

vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))

import {
  amendRequestBody, closingNoteDraftOf, closingNoteField, closingNoteProblems, emptyClosingNoteDraft, isFreeTextOnly, resolveRequestBody, ticketClosingNote
} from '~/utils/closingNote'
import { ticketTimeline } from '~/utils/ticketHistory'
import { mapBackendTicketToStore } from '~~/server/utils/ticketsStore'
import TicketResolveDialog from '~/components/tickets/TicketResolveDialog.vue'
import TicketClosingNoteCard from '~/components/tickets/TicketClosingNoteCard.vue'
import type { MaintenanceTicket, TicketClosingNote } from '~/types/maintenance'

/**
 * The structured closing note in the web app: reading it from the backend, the form's checks and request bodies, the
 * resolve dialog (Issue and Immediate action required, POST .../resolve), the note card (structured block, legacy
 * free-text notes, edit with PATCH .../closing-note) and the ticket page using both.
 */
const note = (overrides: Partial<TicketClosingNote> = {}): TicketClosingNote => ({
  issue: 'Spindle bearing overheated', immediateAction: 'Replaced the bearing', rootCause: null, longTermAction: null, freeText: null,
  source: 'Manual', converterId: null, reviewed: null, recordedBy: 'Anna', recordedAt: '2026-11-26T09:00:00Z', ...overrides
})

describe('closing note fields', () => {
  it('reads the backend fields into one note, null without one', () => {
    expect(ticketClosingNote({ closingNoteIssue: 'Fuse', closingNoteImmediateAction: 'Replaced', closingNoteSource: 'Manual', closingNoteRecordedBy: 'Anna' }))
      .toMatchObject({ issue: 'Fuse', immediateAction: 'Replaced', rootCause: null, source: 'Manual', recordedBy: 'Anna', reviewed: null })
    expect(ticketClosingNote({ ClosingNoteFreeText: 'Replaced the fuse', ClosingNoteSource: 'Manual' })).toMatchObject({ freeText: 'Replaced the fuse', issue: null })
    expect(ticketClosingNote({ closingNoteSource: 'Converted', closingNoteIssue: 'x', closingNoteConverterId: 'm@1', closingNoteReviewed: true }))
      .toMatchObject({ source: 'Converted', converterId: 'm@1', reviewed: true })
    expect(ticketClosingNote({ closingNoteSource: null, closingNoteIssue: null })).toBeNull()
  })

  it('reaches the BFF cache only when the payload carries the note', () => {
    expect(mapBackendTicketToStore({ id: 't1', title: 'x', closingNoteSource: 'Manual', closingNoteFreeText: 'legacy' }).closingNote?.freeText).toBe('legacy')
    expect('closingNote' in mapBackendTicketToStore({ id: 't1', title: 'x' })).toBe(false)
    expect(closingNoteField({ closingNoteSource: null })).toEqual({ closingNote: null })
  })

  it('tells a legacy free-text note from a structured one', () => {
    expect(isFreeTextOnly(note({ issue: null, immediateAction: null, freeText: 'old summary' }))).toBe(true)
    expect(isFreeTextOnly(note({ freeText: 'also typed' }))).toBe(false)
    expect(isFreeTextOnly(null)).toBe(false)
  })

  it('needs issue and immediate action to resolve, and keeps them once set when amending', () => {
    expect(Object.keys(closingNoteProblems(emptyClosingNoteDraft(), 'resolve'))).toEqual(['issue', 'immediateAction'])
    expect(closingNoteProblems({ ...emptyClosingNoteDraft(), issue: 'x', immediateAction: '  ' }, 'resolve')).toEqual({ immediateAction: 'Immediate action is required.' })
    expect(closingNoteProblems({ ...closingNoteDraftOf(note()), issue: '' }, 'amend', note())).toEqual({ issue: 'Issue is required.' })
    // A legacy note has no issue yet: adding only the root cause is fine.
    const legacy = note({ issue: null, immediateAction: null, freeText: 'old' })
    expect(closingNoteProblems({ ...closingNoteDraftOf(legacy), rootCause: 'wear' }, 'amend', legacy)).toEqual({})
    expect(closingNoteProblems({ ...emptyClosingNoteDraft(), issue: 'x'.repeat(4001), immediateAction: 'y' }, 'resolve').issue).toBe('At most 4000 characters.')
  })

  it('builds the request bodies: blank optional parts left out, only changed parts amended', () => {
    expect(resolveRequestBody({ issue: ' Fuse ', immediateAction: 'Replaced', rootCause: ' ', longTermAction: '', freeText: 'typed' }))
      .toEqual({ issue: 'Fuse', immediateAction: 'Replaced', freeText: 'typed' })
    const stored = note({ longTermAction: 'Check monthly' })
    expect(amendRequestBody({ ...closingNoteDraftOf(stored), rootCause: 'Lubrication', longTermAction: '' }, stored)).toEqual({ rootCause: 'Lubrication', longTermAction: '' })
    expect(amendRequestBody(closingNoteDraftOf(stored), stored)).toEqual({})
  })

  it('names the amended parts on the timeline', () => {
    const events = ticketTimeline({
      createdAt: '2026-11-26T08:00:00Z',
      changeHistory: [{ id: 'a', timestamp: '2026-11-26T09:00:00Z', changedBy: 'Bela', field: 'closingNoteRootCause', oldValue: null, newValue: 'Lubrication', note: 'Closing note amended' }]
    }).filter(e => e.kind === 'event') as Array<{ id: string, title: string }>
    expect(events.find(e => e.id === 'change-a')!.title).toBe('Changed closing note: root cause: none → Lubrication')
  })
})

describe('TicketResolveDialog', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  beforeEach(() => {
    fetchMock = vi.fn(async () => ({ id: 't1', status: 'Resolved' }))
    vi.stubGlobal('$fetch', fetchMock)
    // The dialog is teleported to the body; a closed one of the previous test must not answer the queries.
    document.body.innerHTML = ''
  })
  const open = () => mount(TicketResolveDialog, {
    props: { open: true, ticket: { id: 't1', ticketNumber: 'TKT-000042', title: 'Spindle' } },
    attachTo: document.body
  })

  it('keeps Confirm disabled until issue and immediate action are written, then resolves with the note', async () => {
    const wrapper = open()
    await flushPromises()
    const confirm = () => document.querySelector('[data-testid="ticket-confirm-resolve"]') as HTMLButtonElement
    const type = async (key: string, value: string) => {
      const field = document.querySelector(`[data-testid="closing-note-${key}"]`) as HTMLTextAreaElement
      field.value = value
      field.dispatchEvent(new Event('input'))
      await flushPromises()
    }
    expect(confirm().disabled).toBe(true)
    await type('issue', 'Bearing overheated')
    expect(confirm().disabled).toBe(true)
    expect(document.body.textContent).toContain('Immediate action is required.')
    await type('immediateAction', 'Replaced the bearing')
    await type('freeText', 'Ran dry.')
    expect(confirm().disabled).toBe(false)
    confirm().click()
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/tickets/t1/resolve', {
      method: 'POST', body: { issue: 'Bearing overheated', immediateAction: 'Replaced the bearing', freeText: 'Ran dry.' }
    })
    expect(wrapper.emitted('resolved')?.[0]).toEqual([{ id: 't1', status: 'Resolved' }])
    expect(wrapper.emitted('update:open')?.at(-1)).toEqual([false])
    wrapper.unmount()
  })

  it('shows the server refusal and stays open', async () => {
    fetchMock.mockRejectedValueOnce(Object.assign(new Error('400'), { statusCode: 400, data: { code: 2013, codeName: 'ClosingNoteRequired', message: 'A closing note needs the issue and the immediate action.' } }))
    const wrapper = open()
    await flushPromises()
    for (const [key, value] of [['issue', 'a'], ['immediateAction', 'b']]) {
      const field = document.querySelector(`[data-testid="closing-note-${key}"]`) as HTMLTextAreaElement
      field.value = value!
      field.dispatchEvent(new Event('input'))
      await flushPromises()
    }
    ;(document.querySelector('[data-testid="ticket-confirm-resolve"]') as HTMLButtonElement).click()
    await flushPromises()
    expect(document.body.textContent).toContain('A closing note needs the issue and the immediate action.')
    expect(wrapper.emitted('resolved')).toBeFalsy()
    wrapper.unmount()
  })
})

describe('TicketClosingNoteCard', () => {
  it('shows the four parts and the technician note, and amends only what changed', async () => {
    const fetchMock = vi.fn(async () => ({ id: 't1' }))
    vi.stubGlobal('$fetch', fetchMock)
    const wrapper = mount(TicketClosingNoteCard, { props: { ticketId: 't1', note: note({ freeText: 'Ran dry.' }) } })
    expect(wrapper.find('[data-testid="closing-note-show-issue"]').text()).toContain('Spindle bearing overheated')
    expect(wrapper.find('[data-testid="closing-note-show-rootCause"]').text()).toContain('Not recorded yet')
    expect(wrapper.find('[data-testid="closing-note-show-freeText"]').text()).toContain("Technician's note")
    expect(wrapper.find('[data-testid="closing-note-edit"]').text()).toBe('Complete')

    await wrapper.find('[data-testid="closing-note-edit"]').trigger('click')
    await wrapper.find('[data-testid="closing-note-rootCause"]').setValue('Lubrication interval too long')
    await wrapper.find('[data-testid="closing-note-save"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/tickets/t1/closing-note', { method: 'PATCH', body: { rootCause: 'Lubrication interval too long' } })
    expect(wrapper.emitted('changed')).toBeTruthy()
  })

  it('shows a legacy note as the original free text and offers no edit without the right', () => {
    const wrapper = mount(TicketClosingNoteCard, { props: { ticketId: 't1', canEdit: false, note: note({ issue: null, immediateAction: null, freeText: 'Replaced the fuse F3' }) } })
    expect(wrapper.find('[data-testid="closing-note-legacy"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="closing-note-show-freeText"]').text()).toContain('Original note')
    expect(wrapper.find('[data-testid="closing-note-show-freeText"]').text()).toContain('Replaced the fuse F3')
    expect(wrapper.find('[data-testid="closing-note-edit"]').exists()).toBe(false)
  })

  it('says when a note was converted and whether a person reviewed it', () => {
    const wrapper = mount(TicketClosingNoteCard, { props: { ticketId: 't1', note: note({ source: 'Converted', converterId: 'm@1', reviewed: true }) } })
    expect(wrapper.find('[data-testid="closing-note-provenance"]').text()).toContain('reviewed')
  })
})

// ─── The ticket page: Resolve opens the dialog; the note is shown ───────────────

vi.mock('vue-router', () => ({ useRoute: () => ({ params: { id: 't1' }, path: '/dashboard/tickets/t1', query: {} }), useRouter: () => ({ push: vi.fn(), replace: vi.fn() }) }))
vi.mock('~/utils/auth-client', () => ({ authClient: { useSession: () => ref({ data: { user: { name: 'Ada Ampere' } } }), useActiveOrganization: () => ref({ data: null }) } }))
vi.mock('~/composables/usePageBreadcrumb', () => ({ usePageBreadcrumb: vi.fn() }))
const tickets = ref<MaintenanceTicket[]>([])
const updateStatus = vi.fn(async () => ({}))
vi.mock('~/composables/useMaintenance', () => ({
  useMaintenance: () => ({ tickets, updateStatus, setPending: vi.fn(), reserveTicket: vi.fn(), qrPickup: vi.fn() })
}))

describe('ticket page', () => {
  let page: MaintenanceTicket
  beforeEach(() => {
    updateStatus.mockClear()
    page = {
      id: 't1', organizationId: 'org-a', ticketNumber: 'TKT-000086', title: 'Resin bead', description: 'd', status: 'InProgress', priority: 'Medium',
      assignedTechnicianName: 'Ada Ampere', createdAt: '2026-11-26T08:00:00Z', updatedAt: '2026-11-26T09:00:00Z', comments: [], attachments: [], changeHistory: []
    } as unknown as MaintenanceTicket
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => (String(url) === '/api/tickets/t1' ? { ticket: page } : {})))
  })

  let Page: any
  beforeAll(async () => { Page = (await import('~/pages/dashboard/tickets/[id].vue')).default }, 60_000)
  const mountPage = async () => {
    const wrapper = mount(Page, {
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' }, ClientOnly: { template: '<div><slot /></div>' },
          TicketEscalationPanel: true, DynamicUiExtensions: true, TicketServiceLog: true, TicketErrorDefinitionCard: true,
          TicketLinkedTasksPanel: true, MentionedInTasksPanel: true, SkeletonPanes: true, MentionTextarea: true, SearchableTargetCombobox: true,
          TicketResolveDialog: { props: ['open', 'ticket'], template: '<div v-if="open" data-testid="resolve-dialog-stub">{{ ticket?.ticketNumber }}</div>' }
        }
      }
    })
    await flushPromises()
    return wrapper
  }

  it('opens the resolve dialog instead of changing the status', async () => {
    const wrapper = await mountPage()
    expect(wrapper.find('[data-testid="resolve-dialog-stub"]').exists()).toBe(false)
    await wrapper.find('[data-testid="ticket-resolve-button"]').trigger('click')
    expect(wrapper.find('[data-testid="resolve-dialog-stub"]').text()).toBe('TKT-000086')
    expect(updateStatus).not.toHaveBeenCalled()
  })

  it('the side panel (workbench) resolves through the dialog too', async () => {
    const Workbench = (await import('~/components/tickets/TicketDetailWorkbench.vue')).default
    document.body.innerHTML = ''
    const wrapper = mount(Workbench, {
      props: { ticket: page },
      attachTo: document.body,
      global: { stubs: { NuxtLink: { template: '<a><slot /></a>' }, TicketLinkedTasksPanel: true, TicketEscalateDialog: true } }
    })
    await flushPromises()
    await wrapper.find('[data-testid="workbench-resolve-button"]').trigger('click')
    await flushPromises()
    expect(document.body.querySelector('[data-testid="ticket-resolve-dialog"]')).not.toBeNull()
    expect(updateStatus).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('shows the closing note of a resolved ticket', async () => {
    page = { ...page, status: 'Resolved', closingNote: note() } as MaintenanceTicket
    const wrapper = await mountPage()
    expect(wrapper.find('[data-testid="ticket-closing-note"]').text()).toContain('Spindle bearing overheated')
    expect(wrapper.find('[data-testid="ticket-resolve-button"]').exists()).toBe(false)
  })
})
