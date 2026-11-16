import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import {
  expiryText, invalidatedByEdit, isRunRefused, outputLines, reasonError, refusedWrites, requestActions, requestState,
  requestBlocker, rightIsHeld, runAsSummary, runRefusalReason, scopeLabel, sortRequests, upsertRequest
} from '~/utils/lua/access'
import type { LuaAccessRequest, LuaScriptRun } from '~/types/lua'
import LuaRunAsNote from '~/components/lua/LuaRunAsNote.vue'
import LuaRunHistory from '~/components/lua/LuaRunHistory.vue'
import LuaConsoleOutput from '~/components/lua/LuaConsoleOutput.vue'
import LuaAccessRequestDialog from '~/components/lua/LuaAccessRequestDialog.vue'
import LuaAccessDecisionDialog from '~/components/lua/LuaAccessDecisionDialog.vue'
import LuaAccessGrantsPanel from '~/components/lua/LuaAccessGrantsPanel.vue'
import LuaScheduleEditor from '~/components/lua/LuaScheduleEditor.vue'
import SidebarNavLink from '~/components/layout/SidebarNavLink.vue'
import { pickChoice } from './helpers/choiceControls'

/**
 * Lua run-as identity and access requests in the UI (backend 16ead82): who a script runs as, refused
 * runs and refused writes, the request and decision dialogs, the grants panel, the access requests
 * screen, the sidebar count and the live refresh on `LuaAccessRequestChanged`.
 */
let hubHandlers: Array<(event: any) => void> = []
vi.mock('~/services/maintenance', () => ({
  getMaintenanceService: () => ({ subscribeToEvents: (handler: (event: any) => void) => { hubHandlers.push(handler); return () => { hubHandlers = hubHandlers.filter(x => x !== handler) } } })
}))
const viewer = { id: 'usr-me', name: 'Me', role: 'plant_engineering_manager' }
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  const { ref: vueRef } = await import('vue')
  return { ...actual, useAuthSession: () => ({ userRole: vueRef(viewer.role), user: vueRef(viewer) }) }
})
// reka-ui dialogs render in a portal; a plain stand-in keeps the content in the wrapper.
vi.mock('~/components/ui/dialog', () => {
  const pass = (name: string, tag = 'div') => defineComponent({ name, inheritAttrs: false, setup: (_p, { slots, attrs }) => () => h(tag, attrs, slots.default?.()) })
  return {
    Dialog: defineComponent({ name: 'Dialog', props: ['open'], emits: ['update:open'], setup: (p, { slots }) => () => (p.open ? h('div', { 'data-dialog': '' }, slots.default?.()) : null) }),
    DialogContent: pass('DialogContent'), DialogHeader: pass('DialogHeader'), DialogFooter: pass('DialogFooter'),
    DialogTitle: pass('DialogTitle', 'h2'), DialogDescription: pass('DialogDescription', 'p')
  }
})

vi.mock('~/components/ui/sidebar', () => {
  const pass = (name: string) => defineComponent({ name, setup: (_p, { slots }) => () => h('div', slots.default?.()) })
  return { useSidebar: () => ({ setOpenMobile: () => {} }), SidebarMenu: pass('SidebarMenu'), SidebarMenuItem: pass('SidebarMenuItem'), SidebarMenuButton: pass('SidebarMenuButton') }
})

const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (p, { slots }) => () => h('a', { href: typeof p.to === 'string' ? p.to : `${p.to.path}?${new URLSearchParams(p.to.query).toString()}` }, slots.default?.()) })
const stubs = { NuxtLink, Icon: true }

const request = (overrides: Partial<LuaAccessRequest> = {}): LuaAccessRequest => ({
  id: 'req-1', scriptId: 'scr-1', scriptName: 'Nightly torque audit', organizationId: 'org-line-01', right: 'tickets.write',
  reason: 'Creates a preventive ticket when torque drifts.', status: 'Pending', requestedByUserId: 'usr-anna', requestedByName: 'Anna Author',
  requestedAt: '2026-11-15T08:00:00Z', inForce: false, canDecide: true, cannotDecideReason: null, ...overrides
})
const grant = (overrides: Partial<LuaAccessRequest> = {}) => request({
  id: 'req-2', right: 'machines.write', status: 'Approved', inForce: true, decidedByUserId: 'usr-boss', decidedByName: 'Bea Boss',
  decidedAt: '2026-11-15T09:00:00Z', decisionNote: 'Fine for the audit.', expiresAt: '2099-01-01T00:00:00Z', canDecide: null, ...overrides
})
const script = { id: 'scr-1', name: 'Nightly torque audit', organizationId: 'org-line-01', runAsUserId: 'usr-anna', runAsUserName: 'Anna Author' }
const rights = [
  { right: 'machine_groups.write', requiredPolicy: 'EndpointConfigManagement' },
  { right: 'machines.write', requiredPolicy: 'EndpointConfigManagement' },
  { right: 'tickets.write', requiredPolicy: 'MaintenanceOperations' },
  { right: 'tasks.write', requiredPolicy: 'MaintenanceOperations' },
  { right: 'personnel_groups.write', requiredPolicy: 'DelegationManagement' }
]

let fetchMock: ReturnType<typeof vi.fn>
let scriptRequests: LuaAccessRequest[]
let mineRequests: LuaAccessRequest[]
let pendingRequests: LuaAccessRequest[]
let approvalsCount: LuaAccessRequest[]

beforeEach(() => {
  // Hub handlers are kept across tests: the approval count subscribes once per app.
  viewer.id = 'usr-me'
  viewer.role = 'plant_engineering_manager'
  scriptRequests = [request(), grant()]
  mineRequests = []
  pendingRequests = []
  approvalsCount = []
  fetchMock = vi.fn((url: string, options?: any) => {
    const method = options?.method ?? 'GET'
    if (url === '/api/v1/lua/access-rights') return Promise.resolve(rights)
    if (/\/scripts\/[^/]+\/access-requests$/.test(url) && method === 'GET') return Promise.resolve(scriptRequests)
    if (/\/scripts\/[^/]+\/access-requests$/.test(url) && method === 'POST') return Promise.resolve(request({ id: 'req-new', ...options.body, requestedByUserId: 'usr-me', canDecide: false, cannotDecideReason: 'You cannot decide your own request.' }))
    if (url === '/api/v1/lua/access-requests') {
      const view = options?.query?.view
      return Promise.resolve(view === 'mine' ? mineRequests : view === 'approvals' ? approvalsCount : pendingRequests)
    }
    if (/\/access-requests\/[^/]+\/approve$/.test(url)) return Promise.resolve(grant({ id: 'req-1', right: 'tickets.write', expiresAt: options.body.expiresAt, decisionNote: options.body.note }))
    if (/\/access-requests\/[^/]+\/(reject|revoke|cancel)$/.test(url)) return Promise.resolve(request({ status: url.endsWith('reject') ? 'Rejected' : url.endsWith('revoke') ? 'Revoked' : 'Cancelled', canDecide: null }))
    if (/\/runs$/.test(url)) return Promise.resolve({ items: [], total: 0, page: 1, pageSize: 10 })
    return Promise.reject(new Error(`unexpected ${method} ${url}`))
  })
  vi.stubGlobal('$fetch', fetchMock)
  vi.stubGlobal('definePageMeta', vi.fn())
  vi.stubGlobal('useHead', vi.fn())
})
afterEach(() => vi.unstubAllGlobals())

describe('run-as access helpers', () => {
  it('recognises refused runs and refused writes', () => {
    const error = 'Run refused: user anna is suspended. The script runs as its last editor: save it again as a user who holds the rights.'
    expect(isRunRefused(error)).toBe(true)
    expect(runRefusalReason(error)).toMatch(/^user anna is suspended\./)
    expect(isRunRefused('attempt to index a nil value')).toBe(false)
    const output = 'start\n[access] tickets.create refused: tickets.write in org-line-01\ndone\n  [access] machines.set_status refused\n'
    expect(outputLines(output).map(l => l.access)).toEqual([false, true, false, true])
    expect(refusedWrites(output)).toEqual(['tickets.create refused: tickets.write in org-line-01', 'machines.set_status refused'])
    expect(refusedWrites(null)).toEqual([])
  })

  it('words the state of a request: a grant only while it is in force', () => {
    expect(requestState(request()).label).toBe('Awaiting decision')
    expect(requestState(grant())).toEqual({ label: 'In force', tone: 'ok' })
    expect(requestState(grant({ inForce: false, expiresAt: '2020-01-01T00:00:00Z' })).label).toBe('Expired')
    expect(requestState(grant({ inForce: false, expiresAt: null })).label).toBe('Not in force: source changed')
    expect(requestState(request({ status: 'Invalidated' })).label).toBe('Invalidated by an edit')
    expect(expiryText(grant({ expiresAt: null }), String)).toBe('No expiry')
    expect(expiryText(grant(), () => 'D')).toBe('Expires D')
    expect(scopeLabel(null)).toMatch(/^Global script/)
    expect(scopeLabel('org-1')).toBe('Organisation org-1')
  })

  it('offers actions by the server\'s decision flags and says why one is disabled', () => {
    const me = { userId: 'usr-me', mayManage: false }
    expect(requestActions(request(), me).map(a => [a.action, a.disabled])).toEqual([['approve', false], ['reject', false]])
    const blocked = requestActions(request({ canDecide: false, cannotDecideReason: 'You cannot decide your own request.', requestedByUserId: 'usr-me' }), me)
    expect(blocked.map(a => [a.action, a.disabled])).toEqual([['approve', true], ['reject', true], ['cancel', false]])
    expect(blocked[0]!.reason).toBe('You cannot decide your own request.')
    expect(requestActions(grant(), me)).toMatchObject([{ action: 'revoke', disabled: true }])
    expect(requestActions(grant(), me)[0]!.reason).toMatch(/Only the requester/)
    expect(requestActions(grant(), { userId: 'usr-me', mayManage: true })[0]!.disabled).toBe(false)
    expect(requestActions(grant({ requestedByUserId: 'usr-me' }), me)[0]!.disabled).toBe(false)
    expect(requestActions(request({ status: 'Rejected' }), me)).toEqual([])
    expect(requestActions(grant({ inForce: false }), me)).toEqual([])
  })

  it('sorts, merges hub updates and names what an edit invalidates', () => {
    const list = [request({ id: 'c', status: 'Rejected' }), request({ id: 'p' }), grant({ id: 'g' })]
    expect(sortRequests(list).map(r => r.id)).toEqual(['g', 'p', 'c'])
    expect(invalidatedByEdit(list).map(r => r.id)).toEqual(['p', 'g'])
    // A hub event carries no per-viewer flags: the ones this viewer had are kept while it is pending.
    const merged = upsertRequest([request({ id: 'p', canDecide: false, cannotDecideReason: 'why' })], request({ id: 'p', canDecide: null, reason: 'edited' }))
    expect(merged[0]).toMatchObject({ reason: 'edited', canDecide: false, cannotDecideReason: 'why' })
    expect(upsertRequest([], request({ id: 'n' }))).toHaveLength(1)
    expect(reasonError('short')).toMatch(/at least 10/)
    expect(reasonError('long enough reason')).toBeNull()
    expect(reasonError('x'.repeat(2001))).toMatch(/under 2000/)
  })
})

describe('LuaRunAsNote', () => {
  it('names the run-as user with a link and explains what it means', () => {
    const wrapper = mount(LuaRunAsNote, { props: { runAsUserId: 'usr-anna', runAsUserName: 'Anna Author' }, global: { stubs } })
    expect(wrapper.attributes('data-run-as')).toBe('user')
    expect(wrapper.text()).toMatch(/Runs as\s+Anna Author/)
    expect(wrapper.text()).toMatch(/runs are refused until someone who holds the rights saves the script again/)
    expect(wrapper.find('a').attributes('href')).toBe('/dashboard/users/usr-anna')
  })

  it('warns about a script without a run-as user, and words schedules and unsaved scripts', () => {
    const none = mount(LuaRunAsNote, { props: {}, global: { stubs } })
    expect(none.attributes('data-run-as')).toBe('none')
    expect(none.text()).toMatch(/No run-as user: restricted\./)
    expect(none.text()).toMatch(/platform-managed machine groups only/)
    const schedule = mount(LuaRunAsNote, { props: { runAsUserId: 'u', runAsUserName: 'Sam', subject: 'schedule', compact: true }, global: { stubs } })
    expect(schedule.text()).toMatch(/Scheduled runs execute as\s+Sam/)
    expect(mount(LuaRunAsNote, { props: { unsaved: true }, global: { stubs } }).text()).toMatch(/runs as you/)
  })
})

describe('refused runs and refused writes are prominent', () => {
  const run = (overrides: Partial<LuaScriptRun>): LuaScriptRun => ({
    id: 'r1', scriptId: 'scr-1', trigger: 'Schedule', startedAt: '2026-11-14T05:30:01Z', status: 'Failed', durationMs: 5, writesApplied: 0, ...overrides
  })

  it('run history marks them on the row and explains them when opened', async () => {
    fetchMock.mockImplementation((url: string) => /\/runs$/.test(url)
      ? Promise.resolve({ items: [
          run({ id: 'r1', error: 'Run refused: user anna left organisation org-line-01.', runAs: 'Anna Author' }),
          run({ id: 'r2', status: 'Succeeded', output: 'checked 4\n[access] tickets.create refused: needs tickets.write', runAs: 'Anna Author' }),
          run({ id: 'r3', status: 'Succeeded', output: 'ok', runAs: null })
        ], total: 3, page: 1, pageSize: 10 })
      : Promise.reject(new Error(url)))
    const wrapper = mount(LuaRunHistory, { props: { scriptId: 'scr-1' } })
    await flushPromises()
    const rows = wrapper.findAll('[data-testid="run-history-row"]')
    expect(rows[0]!.get('[data-testid="run-refused-mark"]').text()).toMatch(/Run refused: user anna left organisation/)
    expect(rows[1]!.get('[data-testid="run-access-mark"]').text()).toBe('1 write refused')
    expect(rows[2]!.find('[data-testid="run-access-mark"]').exists()).toBe(false)

    await rows[0]!.get('button').trigger('click')
    expect(wrapper.get('[data-testid="run-refused"]').text()).toMatch(/Run refused\s*user anna left organisation org-line-01\./)
    expect(wrapper.get('[data-testid="run-details"]').text()).toContain('Ran as Anna Author.')
    await rows[1]!.get('button').trigger('click')
    expect(wrapper.get('[data-testid="run-access-refusals"]').text()).toMatch(/A write was refused.*tickets\.create refused: needs tickets\.write/s)
    await rows[2]!.get('button').trigger('click')
    expect(wrapper.get('[data-testid="run-details"]').text()).toContain('No run-as user: restricted run.')
  })

  it('run output shows a refused run as a notice and lists refused writes above the log', () => {
    const refused = mount(LuaConsoleOutput, { props: { executing: false, result: { success: false, output: '', error: 'Run refused: role technician lacks RemoteExecution.' } } })
    expect(refused.get('[data-testid="lua-run-refused"]').text()).toMatch(/Run refused\s*role technician lacks RemoteExecution\./)
    const writes = mount(LuaConsoleOutput, { props: { executing: false, result: { success: true, output: 'a\n[access] machines.set_status refused\n[access] tasks.create refused\nb' } } })
    expect(writes.get('[data-testid="lua-access-refusals"]').text()).toMatch(/2 writes were refused/)
    expect(writes.findAll('[data-access-line]')).toHaveLength(2)
    expect(writes.find('[data-testid="lua-run-refused"]').exists()).toBe(false)
  })
})

describe('LuaAccessRequestDialog', () => {
  it('lists the rights from the API, shows the scope and files the request', async () => {
    const wrapper = mount(LuaAccessRequestDialog, { props: { open: true, script, existing: scriptRequests }, global: { stubs } })
    await flushPromises()
    expect(wrapper.findAll('[data-right]').map(r => r.attributes('data-right'))).toEqual(rights.map(r => r.right))
    // tickets.write is pending and machines.write granted: neither can be asked for again.
    expect(wrapper.get('[data-right="tickets.write"] input').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-right="tickets.write"]').text()).toContain('A request is waiting for a decision.')
    expect(wrapper.get('[data-right="machines.write"]').text()).toMatch(/Held\s*granted to this script\./)
    // The rights are asked for this script, so the backend can say which ones its run-as user holds.
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/lua/access-rights', { query: { scriptId: 'scr-1' } })
    expect(wrapper.get('[data-testid="access-request-scope"]').text()).toMatch(/^Organisation org-line-01\./)
    expect(wrapper.get('[data-testid="access-request-scope"]').text()).toMatch(/editing its source invalidates the grant/)

    const send = wrapper.get('[data-testid="access-request-send"]')
    expect(send.attributes('disabled')).toBeDefined()
    await wrapper.get('[data-right="tasks.write"] input').setValue(true)
    await wrapper.get('textarea').setValue('too short')
    expect(send.attributes('disabled')).toBeDefined()
    await wrapper.get('textarea').setValue('  Opens a follow-up task for every drifting station.  ')
    expect(send.attributes('disabled')).toBeUndefined()
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/lua/scripts/scr-1/access-requests', { method: 'POST', body: { right: 'tasks.write', reason: 'Opens a follow-up task for every drifting station.' } })
    expect(wrapper.emitted('filed')![0]![0]).toMatchObject({ id: 'req-new', right: 'tasks.write' })
    expect(wrapper.emitted('update:open')!.at(-1)).toEqual([false])
  })

  it('shows the backend\'s reason when the request is refused, and explains a script without a run-as user', async () => {
    fetchMock.mockImplementation((url: string, options?: any) => options?.method === 'POST'
      ? Promise.reject({ statusCode: 409, data: { message: 'The run-as user already holds tasks.write.' } })
      : Promise.resolve(rights))
    const wrapper = mount(LuaAccessRequestDialog, { props: { open: true, script, existing: [] }, global: { stubs } })
    await flushPromises()
    await wrapper.get('textarea').setValue('A reason that is long enough.')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('[data-testid="access-request-error"]').text()).toBe('The run-as user already holds tasks.write.')
    expect(wrapper.emitted('filed')).toBeUndefined()

    const none = mount(LuaAccessRequestDialog, { props: { open: true, script: { ...script, runAsUserId: null, runAsUserName: null }, existing: [] }, global: { stubs } })
    await flushPromises()
    expect(none.get('[data-testid="access-request-no-run-as"]').text()).toMatch(/no run-as user/)
    expect(none.find('form').exists()).toBe(false)
  })
})

describe('LuaAccessRequestDialog: rights the run-as user already holds', () => {
  const withHeld = (held: string[]) => rights.map(r => ({ ...r, alreadyHeld: held.includes(r.right) }))

  it('words the reasons: held by a grant, held by role, waiting for a decision', () => {
    expect(requestBlocker({ right: 'machines.write' }, [grant()])).toMatch(/^Held: granted/)
    expect(requestBlocker({ right: 'tasks.write', alreadyHeld: true }, [])).toMatch(/^Held: the run-as user already has/)
    expect(requestBlocker({ right: 'tickets.write' }, [request()])).toBe('A request is waiting for a decision.')
    expect(requestBlocker({ right: 'tasks.write', alreadyHeld: false }, [request(), grant()])).toBe('')
    // An expired or invalidated grant holds nothing.
    expect(requestBlocker({ right: 'machines.write' }, [grant({ inForce: false })])).toBe('')
    expect(rightIsHeld({ right: 'tasks.write', alreadyHeld: true })).toBe(true)
    expect(rightIsHeld({ right: 'tickets.write' }, [request()])).toBe(false)
  })

  it('shows a held right as held, does not offer it, and preselects the first right that can be requested', async () => {
    fetchMock.mockImplementation((url: string) => url === '/api/v1/lua/access-rights' ? Promise.resolve(withHeld(['machine_groups.write', 'tasks.write'])) : Promise.reject(new Error(url)))
    const wrapper = mount(LuaAccessRequestDialog, { props: { open: true, script, existing: [] }, global: { stubs } })
    await flushPromises()
    const held = wrapper.get('[data-right="tasks.write"]')
    expect(held.attributes('data-held')).toBeDefined()
    expect(held.get('input').attributes('disabled')).toBeDefined()
    expect(held.text()).toMatch(/Held\s*the run-as user already has this right\./)
    expect(wrapper.get('[data-right="machines.write"]').attributes('data-held')).toBeUndefined()
    expect((wrapper.get('[data-right="machines.write"] input').element as HTMLInputElement).checked).toBe(true)
    expect(wrapper.find('[data-testid="access-request-nothing"]').exists()).toBe(false)
  })

  it('says so when every right is held or requested', async () => {
    fetchMock.mockImplementation(() => Promise.resolve(withHeld(rights.map(r => r.right))))
    const wrapper = mount(LuaAccessRequestDialog, { props: { open: true, script, existing: [] }, global: { stubs } })
    await flushPromises()
    expect(wrapper.get('[data-testid="access-request-nothing"]').text()).toMatch(/nothing to request/)
    await wrapper.get('textarea').setValue('A reason that is long enough.')
    expect(wrapper.get('[data-testid="access-request-send"]').attributes('disabled')).toBeDefined()
  })

  it('a 409 after the dialog loaded shows the reason, re-reads the rights and marks the right as held', async () => {
    let heldNow: string[] = []
    fetchMock.mockImplementation((url: string, options?: any) => {
      if (options?.method === 'POST') { heldNow = ['machine_groups.write']; return Promise.reject({ statusCode: 409, data: { message: 'The run-as user already holds machine_groups.write.' } }) }
      return Promise.resolve(withHeld(heldNow))
    })
    const wrapper = mount(LuaAccessRequestDialog, { props: { open: true, script, existing: [] }, global: { stubs } })
    await flushPromises()
    await wrapper.get('textarea').setValue('A reason that is long enough.')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('[data-testid="access-request-error"]').text()).toBe('The run-as user already holds machine_groups.write.')
    expect(wrapper.get('[data-right="machine_groups.write"]').attributes('data-held')).toBeDefined()
    expect(wrapper.emitted('conflict')).toHaveLength(1)
    // The selection moved to a right that can still be requested; nothing was filed.
    expect((wrapper.get('[data-right="machines.write"] input').element as HTMLInputElement).checked).toBe(true)
    expect(wrapper.emitted('filed')).toBeUndefined()
  })

  it('shows the server\'s reason for a duplicate pending request word for word, not wording of its own', async () => {
    // The backend's ApiError body as the proxy relays it: the reason is `message` (and repeated in `details`).
    const reason = 'A request for machines.write on this script is already waiting for a decision: filed by Bendegúz Filus on 2026-11-16 19:02 UTC. It can be decided or cancelled, not filed again.'
    fetchMock.mockImplementation((url: string, options?: any) => options?.method === 'POST'
      ? Promise.reject({ statusCode: 409, statusMessage: 'Conflict', message: '[POST] "/api/v1/lua/scripts/scr-1/access-requests": 409 Conflict', data: { code: 2005, codeName: 'DuplicateEntity', message: reason, details: reason } })
      : Promise.resolve(rights))
    const wrapper = mount(LuaAccessRequestDialog, { props: { open: true, script, existing: [] }, global: { stubs } })
    await flushPromises()
    await wrapper.get('textarea').setValue('A reason that is long enough.')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('[data-testid="access-request-error"]').text()).toBe(reason)
    expect(wrapper.emitted('conflict')).toHaveLength(1)
    expect(wrapper.emitted('filed')).toBeUndefined()
  })

  it('uses its own sentence for a 409 only when the server gave no reason at all', async () => {
    fetchMock.mockImplementation((url: string, options?: any) => options?.method === 'POST' ? Promise.reject({ statusCode: 409 }) : Promise.resolve(rights))
    const wrapper = mount(LuaAccessRequestDialog, { props: { open: true, script, existing: [] }, global: { stubs } })
    await flushPromises()
    await wrapper.get('textarea').setValue('A reason that is long enough.')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('[data-testid="access-request-error"]').text()).toBe('This right is already held or already requested.')
  })

  it('falls back to the plain list when the per-script answer is refused', async () => {
    fetchMock.mockImplementation((url: string, options?: any) => options?.query?.scriptId ? Promise.reject({ statusCode: 403 }) : Promise.resolve(rights))
    const wrapper = mount(LuaAccessRequestDialog, { props: { open: true, script, existing: [] }, global: { stubs } })
    await flushPromises()
    expect(wrapper.findAll('[data-right]')).toHaveLength(rights.length)
  })
})

describe('the system identity of premade scripts', () => {
  it('is named without a user link, with what it may do and what saving changes', () => {
    const wrapper = mount(LuaRunAsNote, { props: { runAsUserId: 'system:lua', runAsUserName: 'System', runAsIsSystem: true }, global: { stubs } })
    expect(wrapper.attributes('data-run-as')).toBe('system')
    expect(wrapper.find('a').exists()).toBe(false)
    expect(wrapper.text()).toMatch(/Runs as\s+System\s*, the built-in system identity, because this script shipped with Heimdall and nobody has saved it since\./)
    expect(wrapper.text()).toMatch(/tickets and tasks in every organisation and nothing else/)
    expect(wrapper.text()).toMatch(/with or without a change, makes it run as whoever saved it from then on/)
    const compact = mount(LuaRunAsNote, { props: { runAsUserId: 'system:lua', runAsIsSystem: true, compact: true }, global: { stubs } })
    expect(compact.text()).toMatch(/Saving it makes it run as you from then on\./)
    const schedule = mount(LuaRunAsNote, { props: { runAsUserId: 'system:lua', runAsUserName: 'System', runAsIsSystem: true, subject: 'schedule' }, global: { stubs } })
    expect(schedule.text()).toMatch(/Scheduled runs execute as\s+System/)
  })

  it('is summarised for property rows and lists: never a user to link to', () => {
    expect(runAsSummary({ runAsUserId: 'system:lua', runAsUserName: 'System', runAsIsSystem: true })).toEqual({ kind: 'system', label: 'System (built-in identity)', userId: null })
    expect(runAsSummary({ runAsUserId: 'usr-anna', runAsUserName: 'Anna Author' })).toEqual({ kind: 'user', label: 'Anna Author', userId: 'usr-anna' })
    expect(runAsSummary({})).toEqual({ kind: 'none', label: 'No run-as user (restricted)', userId: null })
    expect(runAsSummary(null).kind).toBe('none')
  })

  it('is shown on the script page, in the list and the schedule editor, and a save of such a script asks first', () => {
    const source = (file: string) => fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app', file), 'utf-8')
    const scriptPage = source('pages/dashboard/scripts/[id].vue')
    expect(scriptPage).toMatch(/data-testid="script-runs-as-system"/)
    expect(scriptPage).toMatch(/:run-as-is-system="script\.runAsIsSystem"/)
    expect(scriptPage).not.toMatch(/buildEntityLink\('user', s\.runAsUserId\)/)
    expect(source('components/lua/LuaScriptList.vue')).toMatch(/v-if="s\.runAsIsSystem"/)
    expect(source('components/lua/LuaScheduleEditor.vue')).toMatch(/:run-as-is-system="loaded\?\.runAsIsSystem"/)
    const workbench = source('pages/dashboard/scripts/index.vue')
    expect(workbench).toMatch(/leavesSystem\.value \|\| \(sourceChanged\.value && atRisk\.value\.length\)/)
    expect(workbench).toMatch(/Saving it, with or without a change, makes it run as you from now on/)
  })
})

describe('LuaAccessDecisionDialog', () => {
  it('approves with a note and an expiry', async () => {
    const wrapper = mount(LuaAccessDecisionDialog, { props: { open: true, request: request(), action: 'approve' }, global: { stubs } })
    expect(wrapper.text()).toContain('Creates a preventive ticket when torque drifts.')
    await pickChoice(wrapper, '[data-testid="access-expiry"]', '30 days')
    await wrapper.get('[data-testid="access-note"]').setValue('Until the audit ends.')
    const before = Date.now()
    await wrapper.get('[data-testid="access-decision-confirm"]').trigger('click')
    await flushPromises()
    const [url, options] = fetchMock.mock.calls.at(-1)!
    expect(url).toBe('/api/v1/lua/access-requests/req-1/approve')
    expect(options.body.note).toBe('Until the audit ends.')
    const days = (Date.parse(options.body.expiresAt) - before) / 86_400_000
    expect(days).toBeGreaterThan(29.99)
    expect(days).toBeLessThan(30.01)
    expect(wrapper.emitted('done')![0]![0]).toMatchObject({ status: 'Approved' })
  })

  it('no expiry by default; a custom date must lie in the future', async () => {
    const wrapper = mount(LuaAccessDecisionDialog, { props: { open: true, request: request(), action: 'approve' }, global: { stubs } })
    await pickChoice(wrapper, '[data-testid="access-expiry"]', 'Until…')
    expect(wrapper.get('[data-testid="access-decision-confirm"]').attributes('disabled')).toBeDefined()
    await wrapper.get('[data-testid="access-expiry-date"]').setValue('2020-01-01T00:00')
    expect(wrapper.text()).toContain('Pick a date and time in the future.')
    await pickChoice(wrapper, '[data-testid="access-expiry"]', 'No expiry')
    await wrapper.get('[data-testid="access-decision-confirm"]').trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.at(-1)![1].body).toEqual({ note: undefined, expiresAt: null })
  })

  it('rejects, revokes and withdraws through their endpoints and shows a refusal', async () => {
    for (const [action, endpoint] of [['reject', 'reject'], ['revoke', 'revoke'], ['cancel', 'cancel']] as const) {
      const wrapper = mount(LuaAccessDecisionDialog, { props: { open: true, request: request(), action }, global: { stubs } })
      expect(wrapper.find('[data-testid="access-expiry"]').exists()).toBe(false)
      await wrapper.get('[data-testid="access-decision-confirm"]').trigger('click')
      await flushPromises()
      expect(fetchMock.mock.calls.at(-1)![0]).toBe(`/api/v1/lua/access-requests/req-1/${endpoint}`)
      wrapper.unmount()
    }
    fetchMock.mockImplementation(() => Promise.reject({ statusCode: 403, data: { message: 'You cannot grant tickets.write for organisation org-line-01: you do not hold it there yourself.' } }))
    const wrapper = mount(LuaAccessDecisionDialog, { props: { open: true, request: request(), action: 'approve' }, global: { stubs } })
    await wrapper.get('[data-testid="access-decision-confirm"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="access-decision-error"]').text()).toMatch(/you do not hold it there yourself/)
    expect(wrapper.emitted('done')).toBeUndefined()
  })
})

describe('LuaAccessGrantsPanel', () => {
  const panel = async (props: Record<string, unknown> = {}) => {
    const wrapper = mount(LuaAccessGrantsPanel, { props: { script, canRequest: true, ...props }, global: { stubs } })
    await flushPromises()
    return wrapper
  }

  it('shows grants in force with approver and expiry, pending requests, and that an edit invalidates them', async () => {
    scriptRequests = [request(), grant(), request({ id: 'req-old', status: 'Rejected', canDecide: null })]
    const wrapper = await panel()
    expect(wrapper.text()).toMatch(/saving the script with a changed source invalidates its grants and pending requests/)
    const rows = wrapper.findAll('[data-testid="lua-access-row"]')
    expect(rows.map(r => r.attributes('data-status'))).toEqual(['Approved', 'Pending'])
    expect(rows[0]!.text()).toMatch(/Machines\s*machines\.write\s*In force/)
    expect(rows[0]!.text()).toMatch(/approved by\s+Bea Boss/)
    expect(rows[0]!.get('[data-testid="lua-access-expiry"]').text()).toMatch(/^Expires /)
    expect(rows[0]!.text()).toContain('Decision note: Fine for the audit.')
    expect(rows[0]!.findAll('a').map(a => a.attributes('href'))).toEqual(['/dashboard/users/usr-anna', '/dashboard/users/usr-boss'])
    expect(wrapper.get('[data-testid="lua-access-toggle-closed"]').text()).toBe('Show 1 closed request')
    await wrapper.get('[data-testid="lua-access-toggle-closed"]').trigger('click')
    expect(wrapper.findAll('[data-testid="lua-access-row"]')).toHaveLength(3)
  })

  it('a disabled action says why (cannotDecideReason)', async () => {
    scriptRequests = [request({ canDecide: false, cannotDecideReason: 'The script runs as you: you cannot grant yourself access through it.' })]
    const wrapper = await panel()
    const approve = wrapper.get('[data-action="approve"]')
    expect(approve.attributes('disabled')).toBeDefined()
    expect(approve.attributes('title')).toBe('The script runs as you: you cannot grant yourself access through it.')
    expect(wrapper.get('[data-testid="lua-access-cannot-decide"]').text()).toMatch(/You cannot decide it: The script runs as you/)
  })

  it('approving from the panel calls the API and re-reads the list; the empty state and the request button', async () => {
    const wrapper = await panel()
    await wrapper.get('[data-status="Pending"] [data-action="approve"]').trigger('click')
    await wrapper.get('[data-testid="access-decision-confirm"]').trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([url]) => url === '/api/v1/lua/access-requests/req-1/approve')).toBe(true)
    expect(fetchMock.mock.calls.filter(([url, o]) => /\/scripts\/scr-1\/access-requests$/.test(url) && !o?.method).length).toBeGreaterThan(1)

    scriptRequests = []
    const empty = await panel()
    expect(empty.text()).toContain('No grants and no requests.')
    expect(empty.get('[data-testid="lua-request-access"]').attributes('disabled')).toBeUndefined()
    const reader = await panel({ canRequest: false })
    expect(reader.find('[data-testid="lua-request-access"]').exists()).toBe(false)
    const noRunAs = await panel({ script: { ...script, runAsUserId: null } })
    expect(noRunAs.get('[data-testid="lua-request-access"]').attributes('disabled')).toBeDefined()
  })

  it('refreshes live on LuaAccessRequestChanged for its script only', async () => {
    scriptRequests = [request()]
    const subscribedBefore = hubHandlers.length
    const wrapper = await panel()
    expect(hubHandlers.length).toBe(subscribedBefore + 1)
    const calls = () => fetchMock.mock.calls.filter(([url, o]) => /\/scripts\/scr-1\/access-requests$/.test(url) && !o?.method).length
    const before = calls()
    hubHandlers.forEach(handler => handler({ type: 'LuaAccessRequestChanged', luaAccessRequest: request({ scriptId: 'other' }) }))
    await flushPromises()
    expect(calls()).toBe(before)
    scriptRequests = [grant({ id: 'req-1', right: 'tickets.write' })]
    hubHandlers.forEach(handler => handler({ type: 'LuaAccessRequestChanged', luaAccessRequest: grant({ id: 'req-1', right: 'tickets.write' }) }))
    await flushPromises()
    expect(calls()).toBe(before + 1)
    expect(wrapper.get('[data-testid="lua-access-row"]').attributes('data-status')).toBe('Approved')
    wrapper.unmount()
    expect(hubHandlers.length).toBe(subscribedBefore)
  })
})

describe('/dashboard/scripts/access-requests', () => {
  const page = async (start = '/dashboard/scripts/access-requests') => {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push(start)
    await router.isReady()
    const wrapper = mount((await import('~/pages/dashboard/scripts/access-requests.vue')).default, { global: { plugins: [router], stubs } })
    await flushPromises()
    return { wrapper, router }
  }

  it('"My requests" lists what the viewer filed, open ones first, with withdraw and revoke', async () => {
    mineRequests = [
      request({ id: 'm1', requestedByUserId: 'usr-me', canDecide: false, cannotDecideReason: 'You cannot decide your own request.' }),
      grant({ id: 'm2', requestedByUserId: 'usr-me' }),
      request({ id: 'm3', requestedByUserId: 'usr-me', status: 'Rejected', canDecide: null, decidedByUserId: 'usr-boss', decidedByName: 'Bea Boss', decisionNote: 'Not needed.' })
    ]
    const { wrapper } = await page()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/lua/access-requests', { query: { view: 'mine' } })
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/lua/access-requests', { query: { view: 'all', status: 'Pending' } })
    const table = wrapper.get('[data-testid="mine-table"]')
    expect(table.findAll('tr[data-row-key]')).toHaveLength(2)
    expect(table.get('tr[data-row-key="m1"]').findAll('[data-action]').map(b => b.attributes('data-action'))).toEqual(['cancel'])
    expect(table.get('tr[data-row-key="m2"]').findAll('[data-action]').map(b => b.attributes('data-action'))).toEqual(['revoke'])
    expect(table.findAll('a').map(a => a.attributes('href'))).toContain('/dashboard/scripts/scr-1')
    await pickChoice(wrapper, '[data-testid="mine-filter"]', 'All')
    expect(table.findAll('tr[data-row-key]')).toHaveLength(3)
    expect(table.get('tr[data-row-key="m3"]').text()).toMatch(/Rejected.*Bea Boss.*Not needed\./s)

    await table.get('tr[data-row-key="m1"] [data-action="cancel"]').trigger('click')
    await wrapper.get('[data-testid="access-decision-confirm"]').trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([url]) => url === '/api/v1/lua/access-requests/m1/cancel')).toBe(true)
  })

  it('"Awaiting my approval" puts the decidable requests first and says why the others are not', async () => {
    pendingRequests = [
      request({ id: 'p1', canDecide: false, cannotDecideReason: 'Only a platform administrator decides requests of global scripts.', organizationId: null, requestedAt: '2026-11-14T08:00:00Z' }),
      request({ id: 'p2', canDecide: true })
    ]
    const { wrapper } = await page('/dashboard/scripts/access-requests?tab=approvals')
    expect(wrapper.findAll('[role="tab"]').map(t => t.text().replace(/\s+/g, ''))).toEqual(['Myrequests', 'Awaitingmyapproval1'])
    const rows = wrapper.get('[data-testid="approvals-table"]').findAll('tr[data-row-key]')
    expect(rows.map(r => r.attributes('data-row-key'))).toEqual(['p2', 'p1'])
    expect(rows[0]!.get('[data-action="approve"]').attributes('disabled')).toBeUndefined()
    expect(rows[1]!.get('[data-action="approve"]').attributes('disabled')).toBeDefined()
    expect(rows[1]!.get('[data-action="approve"]').attributes('title')).toBe('Only a platform administrator decides requests of global scripts.')
    expect(rows[1]!.get('[data-testid="cannot-decide-reason"]').text()).toBe('Only a platform administrator decides requests of global scripts.')
    expect(wrapper.text()).toContain('Yours to decide')
    expect(wrapper.text()).toContain('Pending, not yours to decide')

    await rows[0]!.get('[data-action="approve"]').trigger('click')
    expect(wrapper.get('[data-testid="lua-access-decision-dialog"]').attributes('data-action')).toBe('approve')
  })

  it('empty states, and a live refresh when the hub reports a change', async () => {
    const { wrapper } = await page()
    expect(wrapper.text()).toContain('You have not requested access for any script.')
    const lists = () => fetchMock.mock.calls.filter(([url, o]) => url === '/api/v1/lua/access-requests' && o?.query?.view === 'mine').length
    const before = lists()
    mineRequests = [request({ id: 'm9', requestedByUserId: 'usr-me' })]
    hubHandlers.forEach(handler => handler({ type: 'LuaAccessRequestChanged', luaAccessRequest: mineRequests[0] }))
    await flushPromises()
    expect(lists()).toBe(before + 1)
    expect(wrapper.find('tr[data-row-key="m9"]').exists()).toBe(true)
  })
})

describe('where the access screens are linked and counted', () => {
  it('the sidebar entry counts the requests awaiting the viewer', async () => {
    approvalsCount = [request({ id: 'a1' }), request({ id: 'a2' })]
    const { navMenu } = await import('~/constants/menus')
    const item = navMenu.flatMap(g => g.items).find(i => i.link === '/dashboard/scripts')!
    expect((item as { countKey?: string }).countKey).toBe('luaApprovals')
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    const passthrough = (name: string) => defineComponent({ name, setup: (_p, { slots }) => () => h('div', slots.default?.()) })
    const wrapper = mount(SidebarNavLink, {
      props: { item },
      global: {
        plugins: [router],
        stubs: { NuxtLink, Icon: true, SidebarMenu: passthrough('SidebarMenu'), SidebarMenuItem: passthrough('SidebarMenuItem'), SidebarMenuButton: passthrough('SidebarMenuButton') },
        provide: { [Symbol.for('sidebar')]: {} }
      }
    })
    // The count is app-wide state (loaded once); an earlier test may have loaded it, so read it again.
    await (await import('~/composables/useLuaAccess')).useLuaApprovalCount().refresh()
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/lua/access-requests', { query: { view: 'approvals' } })
    expect(wrapper.get('[data-testid="nav-count"]').text()).toMatch(/^2/)
    approvalsCount = []
    hubHandlers.forEach(handler => handler({ type: 'LuaAccessRequestChanged', luaAccessRequest: request() }))
    await flushPromises()
    expect(wrapper.find('[data-testid="nav-count"]').exists()).toBe(false)
  })

  it('the script page shows who it runs as and its grants; the workbench confirms a save that invalidates grants', () => {
    const source = (file: string) => fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app', file), 'utf-8')
    const scriptPage = source('pages/dashboard/scripts/[id].vue')
    expect(scriptPage).toMatch(/<LuaRunAsNote :run-as-user-id="script\.runAsUserId"/)
    expect(scriptPage).toMatch(/<LuaAccessGrantsPanel :script="script" :can-request="canRun"/)
    expect(scriptPage).toMatch(/to="\/dashboard\/scripts\/access-requests"/)
    const workbench = source('pages/dashboard/scripts/index.vue')
    expect(workbench).toMatch(/sourceChanged\.value && atRisk\.value\.length/)
    expect(workbench).toMatch(/title: 'Save and invalidate access grants\?'/)
    expect(workbench).toMatch(/data-testid="access-requests-link"/)
    expect(source('components/lua/LuaScheduleEditor.vue')).toMatch(/<LuaRunAsNote[\s\S]*subject="schedule"/)
    expect(source('services/maintenance/HeimdallSignalRMaintenanceProvider.ts')).toMatch(/hubConnection\.on\('LuaAccessRequestChanged'/)
  })

  it('the schedule editor names who scheduled runs execute as', async () => {
    const schedule = {
      scriptId: 's1', scriptName: 'Nightly', scriptScheduled: true, scriptActive: true, configured: true, enabled: true, kind: 'Cron', cronExpression: '0 * * * *',
      timeZone: 'UTC', timeoutSeconds: 30, maxTimeoutSeconds: 300, missedRunPolicy: 'Skip', targetStationIds: [], targetMachineGroupIds: [], running: false
    }
    fetchMock.mockImplementation((url: string) => url.endsWith('/schedules/preview') ? Promise.resolve({ timeZone: 'UTC', nextRuns: [] }) : Promise.resolve({ ...schedule, runAsUserId: 'usr-sam', runAsUserName: 'Sam Scheduler' }))
    const withUser = mount(LuaScheduleEditor, { props: { scriptId: 's1', canEdit: true }, global: { stubs } })
    await flushPromises()
    expect(withUser.get('[data-testid="schedule-run-as"]').text()).toMatch(/Scheduled runs execute as\s+Sam Scheduler/)
    fetchMock.mockImplementation((url: string) => url.endsWith('/schedules/preview') ? Promise.resolve({ timeZone: 'UTC', nextRuns: [] }) : Promise.resolve(schedule))
    const none = mount(LuaScheduleEditor, { props: { scriptId: 's1', canEdit: true }, global: { stubs } })
    await flushPromises()
    expect(none.get('[data-testid="schedule-run-as"]').attributes('data-run-as')).toBe('none')
  })
})
