import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'

/**
 * Since Y1 (c9df8ee3) remote access, agent commands, diagnostic snapshots and plugin pushes on a client PC without an
 * organisation are for system administrators only (backend OrganizationlessClientPcControl: 403, a push 404). The
 * dashboard says why, and disables the control where it knows the PC has no organisation
 * (follow-up remote-orgless-403; the remote viewer is covered in RemoteQuickViewModal.test.ts).
 */
const rbac = vi.hoisted(() => ({ systemAdmin: false }))
vi.mock('~/composables/useRbacPermission', () => ({
  useRbacPermission: () => ({
    userRole: { value: rbac.systemAdmin ? 'system_admin' : 'engineer' },
    checkCapability: (c: string) => (c === 'canAdministerSystem' ? rbac.systemAdmin : true),
    getCapabilityTooltip: () => ''
  })
}))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn() }) }))
vi.mock('~/components/ui/dialog', () => {
  const pass = (name: string, tag = 'div') => defineComponent({ name, inheritAttrs: false, setup: (_p, { slots, attrs }) => () => h(tag, attrs, slots.default?.()) })
  return {
    Dialog: defineComponent({ name: 'Dialog', props: ['open'], emits: ['update:open'], setup: (p, { slots }) => () => (p.open ? h('div', { 'data-dialog': '' }, slots.default?.()) : null) }),
    DialogContent: pass('DialogContent'), DialogScrollContent: pass('DialogScrollContent'), DialogHeader: pass('DialogHeader'), DialogFooter: pass('DialogFooter'),
    DialogTitle: pass('DialogTitle', 'h2'), DialogDescription: pass('DialogDescription', 'p')
  }
})
const fleet = vi.hoisted(() => ({ controllers: null as any }))
vi.mock('~/composables/useControllers', () => ({
  useControllers: () => ({ controllers: fleet.controllers, fetchControllers: async () => {} })
}))

import {
  ORGANIZATIONLESS_CONTROL_HINT, ORGANIZATIONLESS_REFUSAL_MARKER, knownWithoutOrganization, mayControlClientPc, organizationlessRefusalMessage
} from '~/utils/organizationlessControl'
import { describeAgentCommandError, describeAgentConfigError } from '~/utils/agentCommandErrors'
import { assessPushTarget, type PushTarget } from '~/utils/pluginPush'
import ControllerCommandModal from '~/components/controllers/ControllerCommandModal.vue'
import PluginPushDialog from '~/components/plugins/PluginPushDialog.vue'
import DiagnosticSnapshotPanel from '~/components/debug/DiagnosticSnapshotPanel.vue'

const repo = path.resolve(__dirname, '../../..')
const BACKEND_REFUSAL = 'Only system administrators open remote sessions to, or run commands on, a client PC without an organisation. Assign it to an organisation first.'
const refusal = (status = 403, message = BACKEND_REFUSAL) => Object.assign(new Error('Forbidden'), { statusCode: status, data: { code: 3003, codeName: 'AccessDenied', message } })

beforeEach(() => { rbac.systemAdmin = false })
afterEach(() => vi.unstubAllGlobals())

describe('the organisation-less control rule', () => {
  it('the hint is the agreed text', () => {
    expect(ORGANIZATIONLESS_CONTROL_HINT).toBe('Only system administrators can control a client PC that has no organisation. Assign it to an organisation first.')
  })

  it('the backend\'s refusal text carries the marker the dashboard detects', () => {
    const source = fs.readFileSync(path.join(repo, 'src/backend/Heimdall.Backend.Api/Security/OrganizationlessClientPcControl.cs'), 'utf8')
    const message = /RefusalMessage\s*=\s*"([^"]+)"/.exec(source)?.[1]
    expect(message).toBe(BACKEND_REFUSAL)
    expect(message).toContain(ORGANIZATIONLESS_REFUSAL_MARKER)
  })

  it('blocks only a PC known to have no organisation, and only for non system administrators', () => {
    expect(knownWithoutOrganization(null)).toBe(true)
    expect(knownWithoutOrganization('')).toBe(true)
    expect(knownWithoutOrganization(undefined)).toBe(false)
    expect(knownWithoutOrganization('org-a')).toBe(false)
    expect(mayControlClientPc(null, false)).toBe(false)
    expect(mayControlClientPc(null, true)).toBe(true)
    expect(mayControlClientPc('org-a', false)).toBe(true)
    expect(mayControlClientPc(undefined, false)).toBe(true)
  })

  it('recognises the backend refusal by its text, or a 403 for a PC known to have none', () => {
    expect(organizationlessRefusalMessage(refusal())).toBe(ORGANIZATIONLESS_CONTROL_HINT)
    expect(organizationlessRefusalMessage(refusal(403, ''), null)).toBe(ORGANIZATIONLESS_CONTROL_HINT)
    expect(organizationlessRefusalMessage(refusal(403, ''), 'org-a')).toBeNull()
    expect(organizationlessRefusalMessage(refusal(403, ''))).toBeNull()
    expect(organizationlessRefusalMessage(refusal(404, 'Not found'), null)).toBeNull()
    expect(organizationlessRefusalMessage(refusal(404, 'Not found'), null, [403, 404])).toBe(ORGANIZATIONLESS_CONTROL_HINT)
    expect(organizationlessRefusalMessage(new Error('offline'), null)).toBeNull()
  })

  it('agent command errors explain it instead of a bare "not allowed"', () => {
    expect(describeAgentCommandError(refusal())).toBe(ORGANIZATIONLESS_CONTROL_HINT)
    expect(describeAgentConfigError(refusal(), { TelemetryIntervalSeconds: 30 })).toBe(ORGANIZATIONLESS_CONTROL_HINT)
    expect(describeAgentCommandError(refusal(403, 'Access denied for the requested operation.'))).toBe('You are not allowed to send this command to agents.')
  })
})

describe('the agent command dialog', () => {
  const controller = (organizationId: string | null | undefined) => ({ id: 'pc-1', hostname: 'IPC-1', name: 'IPC-1', organizationId }) as any
  const queueButton = (w: ReturnType<typeof mount>) => w.findAll('button').find(b => b.text().includes('Queue Command'))!

  it('is disabled with the hint for a PC without an organisation, unless a system administrator opens it', async () => {
    const fetchMock = vi.fn(async () => ({ message: 'queued' }))
    vi.stubGlobal('$fetch', fetchMock)
    const blocked = mount(ControllerCommandModal, { props: { controller: controller(null), open: true } })
    await flushPromises()
    expect(blocked.get('[data-testid="command-organizationless-note"]').text()).toBe(ORGANIZATIONLESS_CONTROL_HINT)
    expect(queueButton(blocked).attributes('disabled')).toBeDefined()
    await blocked.get('form').trigger('submit')
    expect(fetchMock).not.toHaveBeenCalled()

    rbac.systemAdmin = true
    const admin = mount(ControllerCommandModal, { props: { controller: controller(null), open: true } })
    await flushPromises()
    expect(admin.find('[data-testid="command-organizationless-note"]').exists()).toBe(false)

    rbac.systemAdmin = false
    const assigned = mount(ControllerCommandModal, { props: { controller: controller('org-a'), open: true } })
    await flushPromises()
    expect(assigned.find('[data-testid="command-organizationless-note"]').exists()).toBe(false)
  })
})

describe('plugin push targets', () => {
  const plugin = { pluginId: 'acme.gauge', name: 'Gauge reader', version: '1.2.0', capabilities: ['plc.read'], confinement: { level: 'standard' } } as any
  const target = (over: Partial<PushTarget> = {}): PushTarget => ({ id: 'pc-1', name: 'PRESS-IPC-01', hostname: 'press-ipc-01', machineIdentifier: 'm-1', osVersion: 'Ubuntu 24.04 LTS', lastOnline: new Date().toISOString(), inventoryItems: [], ...over })

  it('a PC without an organisation receives pushes from system administrators only', () => {
    expect(assessPushTarget(plugin, target({ organizationId: null }))).toMatchObject({ canReceive: false, blockedReason: ORGANIZATIONLESS_CONTROL_HINT })
    expect(assessPushTarget(plugin, target({ organizationId: null }), { canAdministerSystem: true })).toMatchObject({ canReceive: true, blockedReason: '' })
    expect(assessPushTarget(plugin, target({ organizationId: 'org-a' }))).toMatchObject({ canReceive: true, blockedReason: '' })
    expect(assessPushTarget(plugin, target({ machineIdentifier: undefined, organizationId: 'org-a' })).blockedReason).toMatch(/machine identifier/)
  })

  it('the dialog shows why and does not offer it; a refused push says why', async () => {
    fleet.controllers = ref([
      target({ id: 'pc-shared', name: 'SHARED-IPC', organizationId: null }),
      // Organisation not known to the list: left to the backend, which refuses with its text.
      target({ id: 'pc-unknown', name: 'OTHER-IPC', organizationId: undefined })
    ])
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts?: any) => {
      if (opts?.method === 'POST') throw refusal()
      if (String(url).includes('/commands')) return { items: [] }
      throw new Error(`unexpected ${url}`)
    }))
    const wrapper = mount(PluginPushDialog, { props: { open: false, plugin }, global: { stubs: { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } } } })
    await wrapper.setProps({ open: true })
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-push-target-pc-shared"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-testid="plugin-push-target-pc-unknown"]').attributes('disabled')).toBeUndefined()
    expect(wrapper.get('[data-testid="plugin-push-blocked"]').text()).toBe(ORGANIZATIONLESS_CONTROL_HINT)

    await wrapper.get('[data-testid="plugin-push-target-pc-unknown"]').setValue(true)
    await wrapper.get('[data-testid="plugin-push-next"]').trigger('click')
    await wrapper.get('[data-testid="plugin-push-confirm-button"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-push-result-pc-unknown"]').text()).toContain(ORGANIZATIONLESS_CONTROL_HINT)
  })
})

describe('the diagnostic snapshot panel (dev builds)', () => {
  const snapshotButton = (w: ReturnType<typeof mount>) => w.findAll('button').find(b => b.text().includes('Snapshot'))!

  it('is disabled with the hint for a PC without an organisation', async () => {
    const fetchMock = vi.fn(async () => ({}))
    vi.stubGlobal('$fetch', fetchMock)
    const wrapper = mount(DiagnosticSnapshotPanel, { props: { controller: { id: 'pc-1', organizationId: null } } })
    expect(wrapper.get('[data-testid="snapshot-organizationless-note"]').text()).toBe(ORGANIZATIONLESS_CONTROL_HINT)
    expect(snapshotButton(wrapper).attributes('disabled')).toBeDefined()
    await snapshotButton(wrapper).trigger('click')
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('explains the backend refusal when the organisation was not known', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => { throw refusal() }))
    const wrapper = mount(DiagnosticSnapshotPanel, { props: { controller: { id: 'pc-1' } } })
    await snapshotButton(wrapper).trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain(ORGANIZATIONLESS_CONTROL_HINT)
  })
})
