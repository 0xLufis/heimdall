import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import {
  agentConfirmation, agentOutcomeDetail, agentOutcomeMessage, assessPushTarget, commandOfPush, deliveryOf, hostFamily, pushedCommandId, type AgentCommandRow, type PushTarget
} from '~/utils/pluginPush'
import type { PluginManifest, ReportedPlugin } from '~/utils/agentPlugins'

/**
 * Pushing a registered plugin to agents from /dashboard/plugins: which targets are warned about
 * (an agent that cannot apply the declared confinement refuses the plugin), and the words of the
 * result. The server queues a command, the agent fetches it and reports the command's outcome (run, or
 * failed with its reason); "installed" is only ever said from the agent's own `plugin:<id>` report.
 */
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn() }) }))
vi.mock('~/components/ui/dialog', () => {
  const pass = (name: string, tag = 'div') => defineComponent({ name, inheritAttrs: false, setup: (_p, { slots, attrs }) => () => h(tag, attrs, slots.default?.()) })
  return {
    Dialog: defineComponent({ name: 'Dialog', props: ['open'], emits: ['update:open'], setup: (p, { slots }) => () => (p.open ? h('div', { 'data-dialog': '' }, slots.default?.()) : null) }),
    DialogContent: pass('DialogContent'), DialogScrollContent: pass('DialogScrollContent'), DialogHeader: pass('DialogHeader'), DialogFooter: pass('DialogFooter'),
    DialogTitle: pass('DialogTitle', 'h2'), DialogDescription: pass('DialogDescription', 'p')
  }
})

const fleet = vi.hoisted(() => ({ controllers: null as any, fetchControllers: null as any }))
vi.mock('~/composables/useControllers', () => ({
  useControllers: () => ({ controllers: fleet.controllers, fetchControllers: fleet.fetchControllers })
}))

import PluginPushDialog from '~/components/plugins/PluginPushDialog.vue'

const plugin = (over: Partial<PluginManifest> = {}): PluginManifest => ({ pluginId: 'acme.gauge', name: 'Gauge reader', version: '1.2.0', capabilities: ['plc.read'], confinement: { level: 'standard' }, ...over })
const component = (id: string, status: Record<string, unknown>) => ({ name: `plugin:${id}`, metadata: { pluginId: id, name: id, ...status } })
const target = (over: Partial<PushTarget> = {}): PushTarget => ({ id: 'pc-1', name: 'PRESS-IPC-01', hostname: 'press-ipc-01', machineIdentifier: 'm-1', osVersion: 'Ubuntu 24.04 LTS', lastOnline: new Date().toISOString(), inventoryItems: [], ...over })
const reported = (over: Partial<ReportedPlugin> = {}): ReportedPlugin => ({
  pluginId: 'acme.gauge', name: 'Gauge reader', version: '1.2.0', kind: 'Service', isBuiltIn: false, isSigned: true, enabled: true, state: 'Running', health: 'Healthy', restarts: 0, capabilities: [], runtime: null, lua: null, confinement: null, ...over
})

describe('which targets can apply the declared confinement', () => {
  it('reads the host family from the reported operating system', () => {
    expect(hostFamily('Microsoft Windows 11 IoT Enterprise')).toBe('windows')
    expect(hostFamily('Ubuntu 24.04 LTS')).toBe('linux')
    expect(hostFamily('')).toBe('unknown')
    expect(hostFamily(undefined)).toBe('unknown')
  })

  it('an unconfined plugin is refused everywhere, unless the agent has shown it allows unconfined plugins', () => {
    const none = plugin({ confinement: { level: 'none' } })
    const refuses = assessPushTarget(none, target())
    expect(refuses.outlook).toBe('refuses')
    expect(refuses.reason).toMatch(/AllowUnconfinedPlugins/)
    const allowed = assessPushTarget(none, target({ inventoryItems: [component('other.plugin', { extra: { confinement: { level: 'none', applied: false, unconfinedByPolicy: true } } })] }))
    expect(allowed.outlook).toBe('unconfined')
    expect(allowed.reason).toMatch(/without that confinement/)
  })

  it('Windows agents refuse strict plugins and standard plugins that do not declare the network', () => {
    const windows = target({ osVersion: 'Microsoft Windows 10 IoT' })
    expect(assessPushTarget(plugin({ confinement: { level: 'strict' } }), windows).outlook).toBe('refuses')
    expect(assessPushTarget(plugin({ capabilities: ['plc.read'] }), windows).outlook).toBe('refuses')
    expect(assessPushTarget(plugin({ capabilities: ['network', 'plc.read'] }), windows).outlook).toBe('unknown')
    // A schema-1 manifest lists no capabilities: nothing is predicted for it.
    expect(assessPushTarget(plugin({ capabilities: null }), windows).outlook).toBe('unknown')
    // The same plugins on Linux are not predicted to be refused.
    expect(assessPushTarget(plugin({ confinement: { level: 'strict' } }), target()).outlook).toBe('unknown')
  })

  it('a Lua plugin is never refused for its confinement level: it runs in the agent\'s Lua sandbox', () => {
    const lua = plugin({ runtimeType: 'Lua', entrypoint: 'main.lua', confinement: { level: 'none' } })
    const windows = target({ osVersion: 'Microsoft Windows 10 IoT' })
    const refusedBefore = target({ inventoryItems: [component('other.plugin', { name: 'Other', extra: { confinement: { level: 'standard', applied: false, refusal: 'The agent does not run as root.' } } })] })
    for (const t of [target(), windows, refusedBefore]) {
      const a = assessPushTarget(lua, t)
      expect(a.outlook).toBe('sandbox')
      expect(a.reason).toContain('no OS confinement applies')
    }
    expect(assessPushTarget(plugin({ runtimeType: 'lua', confinement: { level: 'strict' } }), windows).outlook).toBe('sandbox')
  })

  it('uses what the agent itself reported: a refusal for another plugin, or a confinement it applied', () => {
    const refusedBefore = target({ inventoryItems: [component('other.plugin', { name: 'Other', extra: { confinement: { level: 'standard', applied: false, refusal: 'The agent does not run as root.' } } })] })
    const a = assessPushTarget(plugin(), refusedBefore)
    expect(a.outlook).toBe('refuses')
    expect(a.reason).toContain('The agent does not run as root.')
    const confines = target({ inventoryItems: [component('other.plugin', { extra: { confinement: { level: 'standard', mechanism: 'systemd', applied: true } } })] })
    expect(assessPushTarget(plugin(), confines).outlook).toBe('confines')
    // Nothing reported: not known, and it says so instead of promising.
    expect(assessPushTarget(plugin(), target()).outlook).toBe('unknown')
  })

  it('reports what the agent already has, and that a PC without a machine identifier cannot receive commands', () => {
    const has = assessPushTarget(plugin(), target({ inventoryItems: [component('acme.gauge', { version: '1.1.0', state: 'Running' })] }))
    expect(has.reported).toMatchObject({ pluginId: 'acme.gauge', version: '1.1.0' })
    expect(assessPushTarget(plugin(), target({ machineIdentifier: '' })).canReceive).toBe(false)
  })
})

describe('the result of a push, in words that are true', () => {
  const pushedAt = Date.parse('2026-11-16T12:00:00Z')
  const command = (over: Partial<AgentCommandRow> = {}): AgentCommandRow => ({ id: 'c-1', type: 'INSTALL_PLUGIN', status: 'queued', createdAt: '2026-11-16T12:00:01Z', ...over })

  it('finds the install command this push queued, not an older one or another type', () => {
    const older = command({ id: 'old', createdAt: '2026-11-16T09:00:00Z', status: 'delivered' })
    const other = command({ id: 'cfg', type: 'UPDATE_CONFIG' })
    const mine = command({ id: 'mine' })
    expect(commandOfPush([other, mine, older], pushedAt)?.id).toBe('mine')
    expect(commandOfPush([older, other], pushedAt)).toBeNull()
    expect(commandOfPush(undefined, pushedAt)).toBeNull()
  })

  it('follows the command id the push answered, and matches by time only without one', () => {
    // Another plugin's install queued a moment earlier on the same client PC: the time match would take it.
    const neighbour = command({ id: '0b0b0b0b-0000-4000-8000-000000000001', createdAt: '2026-11-16T12:00:00.500Z' })
    const mine = command({ id: '0a0a0a0a-0000-4000-8000-000000000002', createdAt: '2026-11-16T12:00:01Z' })
    expect(commandOfPush([neighbour, mine], pushedAt)?.id).toBe(neighbour.id)
    expect(commandOfPush([neighbour, mine], pushedAt, mine.id)?.id).toBe(mine.id)
    expect(commandOfPush([neighbour, mine], pushedAt, mine.id.toUpperCase())?.id).toBe(mine.id)
    // With an id there is no falling back to "some install command": not listed means not found.
    expect(commandOfPush([neighbour], pushedAt, mine.id)).toBeNull()
    expect(pushedCommandId({ message: 'queued', commandId: ` ${mine.id} ` })).toBe(mine.id)
    for (const answer of [{ message: 'queued' }, { commandId: '' }, { commandId: null }, { commandId: 7 }, null, undefined, 'queued']) expect(pushedCommandId(answer)).toBeNull()
  })

  it('maps the command list to queued, delivered, the agent\'s outcome or expired, never to installed', () => {
    expect(deliveryOf(null)).toBe('queued')
    expect(deliveryOf(command())).toBe('queued')
    expect(deliveryOf(command({ status: 'delivered' }))).toBe('delivered')
    expect(deliveryOf(command({ status: 'completed', result: 'Plugin acme.gauge 1.2.0 installed' }))).toBe('completed')
    // "expired" only for the command the agent never fetched.
    expect(deliveryOf(command({ status: 'failed', result: 'expired' }))).toBe('expired')
  })

  it('shows a failure the agent reported as a failure with its reason, not as expired (follow-up plugin-push-failed)', () => {
    const reason = 'Signature verification failed: the command was issued in the future'
    const failed = command({ status: 'failed', result: reason, deliveredAt: '2026-11-16T12:00:30Z' })
    expect(deliveryOf(failed)).toBe('failed')
    expect(agentOutcomeMessage(failed)).toBe(reason)
    expect(agentOutcomeDetail(failed)).toBe(`The agent's reason: ${reason}.`)
    // A failure without a reason, or without a result at all, is still not an expiry.
    expect(deliveryOf(command({ status: 'failed', result: '' }))).toBe('failed')
    expect(deliveryOf(command({ status: 'failed', result: null }))).toBe('failed')
    expect(agentOutcomeDetail(command({ status: 'failed', result: '' }))).toBe('The agent gave no reason.')
    // The agent's message for a run; nothing to add for the other states.
    expect(agentOutcomeDetail(command({ status: 'completed', result: 'Installed.' }))).toBe('The agent said: Installed.')
    expect(agentOutcomeDetail(command({ status: 'completed', result: '' }))).toBe('')
    expect(agentOutcomeDetail(command({ status: 'failed', result: 'expired' }))).toBe('')
    expect(agentOutcomeMessage(command({ status: 'failed', result: 'expired' }))).toBe('')
    expect(agentOutcomeDetail(command({ status: 'delivered' }))).toBe('')
    expect(agentOutcomeDetail(null)).toBe('')
  })

  it('says installed only when the agent reports the pushed version, and not for a report that predates the push', () => {
    expect(agentConfirmation(plugin(), null, null)).toBeNull()
    expect(agentConfirmation(plugin(), null, reported())).toMatchObject({ tone: 'ok', label: 'Agent reports 1.2.0 installed' })
    expect(agentConfirmation(plugin(), reported({ version: '1.1.0' }), reported({ version: '1.1.0' }))).toMatchObject({ tone: 'neutral', label: 'Agent reports 1.1.0' })
    expect(agentConfirmation(plugin(), reported(), reported())?.label).toMatch(/already reported/)
    expect(agentConfirmation(plugin(), null, reported({ confinement: { refusal: 'Cannot be confined on this host.' } }))).toMatchObject({ tone: 'bad', label: 'Agent refused it', detail: 'Cannot be confined on this host.' })
  })
})

describe('PluginPushDialog', () => {
  const fetchMock = vi.fn()
  const windowsPc = target({ id: 'pc-win', name: 'WELD-IPC-07', hostname: 'weld-ipc-07', osVersion: 'Microsoft Windows 10 IoT', lastOnline: null })
  const linuxPc = target()
  const unregistered = target({ id: 'pc-new', name: 'NEW-IPC', machineIdentifier: '' })

  const MINE = '7f3c9a10-0000-4000-8000-00000000000a'
  /** What the backend answers to a push; one without `commandId` is a backend older than the field. */
  let pushAnswer: Record<string, unknown>
  /** Newest first, like the backend: this push's command, and another plugin's install queued just before it. */
  let commandList: () => AgentCommandRow[]

  beforeEach(() => {
    pushAnswer = { message: 'queued', commandId: MINE }
    commandList = () => [
      { id: MINE, type: 'INSTALL_PLUGIN', status: 'delivered', createdAt: new Date().toISOString(), createdBy: 'Sally Vance', deliveredAt: new Date().toISOString(), summary: 'Install plugin acme.gauge 1.2.0' },
      { id: 'c-neighbour', type: 'INSTALL_PLUGIN', status: 'queued', createdAt: new Date(Date.now() - 2_000).toISOString(), createdBy: 'Omar Haddad', summary: 'Install plugin other.plugin 3.0.0' }
    ]
    fleet.controllers = ref([linuxPc, windowsPc, unregistered])
    fleet.fetchControllers = vi.fn(async () => {})
    fetchMock.mockReset()
    fetchMock.mockImplementation(async (url: string, opts?: any) => {
      if (opts?.method === 'POST' && url.includes('/push/agent/pc-win')) throw Object.assign(new Error('503'), { statusCode: 503, data: { message: 'The server has no signing key.' } })
      if (opts?.method === 'POST') return pushAnswer
      if (url.includes('/AgentCommand/')) return { items: commandList() }
      throw new Error(`unexpected ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => { vi.unstubAllGlobals() })

  const open = async () => {
    const wrapper = mount(PluginPushDialog, { props: { open: false, plugin: plugin() }, global: { stubs: { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } } } })
    await wrapper.setProps({ open: true })
    await flushPromises()
    return wrapper
  }

  it('lists the client PCs with their online state and the declared confinement, and warns where the agent will refuse', async () => {
    const wrapper = await open()
    expect(wrapper.get('[data-testid="plugin-push-confinement"]').text()).toMatch(/Standard/)
    const list = wrapper.get('[data-testid="plugin-push-targets"]').text()
    expect(list).toContain('PRESS-IPC-01')
    expect(list).toContain('Online')
    expect(list).toContain('WELD-IPC-07')
    expect(list).toContain('Never reported')
    expect(list).toMatch(/Will refuse/)
    expect(list).toMatch(/Windows agents cannot limit the network/)
    // A PC the server cannot sign for is not selectable.
    expect(wrapper.get('[data-testid="plugin-push-target-pc-new"]').attributes('disabled')).toBeDefined()

    await wrapper.get('[data-testid="plugin-push-search"]').setValue('weld')
    expect(wrapper.get('[data-testid="plugin-push-targets"]').text()).not.toContain('PRESS-IPC-01')
    expect(wrapper.get('[data-testid="plugin-push-next"]').attributes('disabled')).toBeDefined()
  })

  it('a Lua plugin: the dialog names the Lua sandbox and warns no target that it will refuse', async () => {
    const wrapper = mount(PluginPushDialog, { props: { open: false, plugin: plugin({ runtimeType: 'Lua', entrypoint: 'main.lua', confinement: { level: 'strict' } }) }, global: { stubs: { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } } } })
    await wrapper.setProps({ open: true })
    await flushPromises()
    const box = wrapper.get('[data-testid="plugin-push-confinement"]')
    expect(box.attributes('data-runtime')).toBe('lua')
    expect(box.text()).toMatch(/No OS confinement applies/)
    expect(wrapper.get('[data-testid="plugin-push-targets"]').text()).not.toMatch(/Will refuse/)
  })

  it('confirms with the warnings, queues one command per target and reports queued / delivered / not queued, never installed', async () => {
    const wrapper = await open()
    await wrapper.get('[data-testid="plugin-push-select-shown"]').trigger('click')
    expect(wrapper.get('[data-testid="plugin-push-count"]').text()).toMatch(/^2 selected/)
    await wrapper.get('[data-testid="plugin-push-next"]').trigger('click')
    expect(wrapper.get('[data-testid="plugin-push-warning-refuse"]').text()).toMatch(/1 of them will refuse/)
    expect(wrapper.get('[data-testid="plugin-push-offline-note"]').text()).toContain('WELD-IPC-07')

    await wrapper.get('[data-testid="plugin-push-confirm-button"]').trigger('click')
    await flushPromises()

    const posts = fetchMock.mock.calls.filter(c => c[1]?.method === 'POST').map(c => c[0])
    expect(posts).toEqual(['/api/v1/Plugin/acme.gauge/push/agent/pc-1', '/api/v1/Plugin/acme.gauge/push/agent/pc-win'])
    const ok = wrapper.get('[data-testid="plugin-push-result-pc-1"]')
    expect(ok.attributes('data-delivery')).toBe('delivered')
    expect(ok.text()).toMatch(/Delivered/)
    expect(ok.text()).toMatch(/has not reported the outcome yet/)
    expect(ok.text()).toMatch(/does not say it is installed/)
    expect(ok.text()).toMatch(/has not reported this plugin/)
    expect(ok.get('a').attributes('href')).toBe('/dashboard/clients/pc-1?tab=software')
    // The row follows the command the push answered (not the neighbour's, queued earlier) and names who queued it.
    const followed = wrapper.get('[data-testid="plugin-push-command-pc-1"]')
    expect(followed.text()).toBe('Command 7f3c9a10, queued by Sally Vance')
    expect(followed.get('a').attributes('href')).toBe('/dashboard/clients/pc-1?tab=commands')
    expect(wrapper.find('[data-testid="plugin-push-command-pc-win"]').exists()).toBe(false)
    const refused = wrapper.get('[data-testid="plugin-push-result-pc-win"]')
    expect(refused.attributes('data-delivery')).toBe('not-queued')
    expect(refused.text()).toContain('The server has no signing key.')
    expect(wrapper.get('[data-testid="plugin-push-summary"]').text()).toMatch(/1 delivered, 1 not queued/)
    // Only the queued target's command list is read.
    expect(fetchMock.mock.calls.filter(c => String(c[0]).includes('/AgentCommand/')).map(c => c[0])).toEqual(['/api/v1/AgentCommand/pc-1'])

    // The agent's next report shows the pushed version: only now does the row say installed.
    fleet.controllers.value = [{ ...linuxPc, inventoryItems: [component('acme.gauge', { version: '1.2.0', state: 'Running' })] }, windowsPc, unregistered]
    await wrapper.get('[data-testid="plugin-push-refresh"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-push-result-pc-1"]').text()).toMatch(/Agent reports 1\.2\.0 installed/)
  })
})

describe('PluginPushDialog when the agent reports the outcome (follow-up plugin-push-failed)', () => {
  const fetchMock = vi.fn()
  afterEach(() => { vi.unstubAllGlobals() })

  const pushTo = async (listed: () => AgentCommandRow[]) => {
    fleet.controllers = ref([target()])
    fleet.fetchControllers = vi.fn(async () => {})
    fetchMock.mockReset()
    fetchMock.mockImplementation(async (url: string, opts?: any) => {
      if (opts?.method === 'POST') return { message: 'queued', commandId: 'c-install' }
      if (url.includes('/AgentCommand/')) return { items: listed() }
      throw new Error(`unexpected ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
    const wrapper = mount(PluginPushDialog, { props: { open: false, plugin: plugin() }, global: { stubs: { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } } } })
    await wrapper.setProps({ open: true })
    await flushPromises()
    await wrapper.get('[data-testid="plugin-push-select-shown"]').trigger('click')
    await wrapper.get('[data-testid="plugin-push-next"]').trigger('click')
    await wrapper.get('[data-testid="plugin-push-confirm-button"]').trigger('click')
    await flushPromises()
    return wrapper
  }
  const row = (over: Partial<AgentCommandRow>): AgentCommandRow => ({ id: 'c-install', type: 'INSTALL_PLUGIN', status: 'delivered', createdAt: new Date().toISOString(), createdBy: 'Sally Vance', deliveredAt: new Date().toISOString(), ...over })

  it('a failure the agent reported shows as failed with the agent\'s reason, not as expired', async () => {
    const wrapper = await pushTo(() => [row({ status: 'failed', result: 'Signature verification failed: the command was issued in the future' })])
    const result = wrapper.get('[data-testid="plugin-push-result-pc-1"]')
    expect(result.attributes('data-delivery')).toBe('failed')
    expect(result.text()).toMatch(/Failed/)
    expect(result.text()).toContain("The agent's reason: Signature verification failed: the command was issued in the future.")
    expect(result.text()).not.toMatch(/expired/i)
    expect(wrapper.get('[data-testid="plugin-push-summary"]').text()).toMatch(/^1 failed/)
  })

  it('a command the agent never fetched still shows as expired, and a run as run by the agent', async () => {
    const expired = await pushTo(() => [row({ status: 'failed', result: 'expired', deliveredAt: null })])
    const expiredRow = expired.get('[data-testid="plugin-push-result-pc-1"]')
    expect(expiredRow.attributes('data-delivery')).toBe('expired')
    expect(expiredRow.text()).toMatch(/did not fetch the command before it expired/)
    expect(expired.get('[data-testid="plugin-push-summary"]').text()).toMatch(/^1 expired/)

    const run = await pushTo(() => [row({ status: 'completed', result: 'Plugin acme.gauge 1.2.0 installed' })])
    const runRow = run.get('[data-testid="plugin-push-result-pc-1"]')
    expect(runRow.attributes('data-delivery')).toBe('completed')
    expect(runRow.text()).toMatch(/Run by the agent/)
    expect(runRow.text()).toContain('The agent said: Plugin acme.gauge 1.2.0 installed.')
    // Running the command is not "installed": that still waits for the agent's plugin report.
    expect(runRow.text()).toMatch(/has not reported this plugin/)
    expect(run.get('[data-testid="plugin-push-summary"]').text()).toMatch(/^1 run by the agent/)
  })
})

describe('PluginPushDialog against a backend that answers no command id', () => {
  const fetchMock = vi.fn()
  afterEach(() => { vi.unstubAllGlobals() })

  it('matches the first install command since the push by time, and says so', async () => {
    fleet.controllers = ref([target()])
    fleet.fetchControllers = vi.fn(async () => {})
    let listed: AgentCommandRow[] = [{ id: 'c-old-backend', type: 'INSTALL_PLUGIN', status: 'queued', createdAt: new Date().toISOString(), createdBy: null }]
    fetchMock.mockImplementation(async (url: string, opts?: any) => {
      if (opts?.method === 'POST') return { message: 'queued' }
      if (url.includes('/AgentCommand/')) return { items: listed }
      throw new Error(`unexpected ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
    const wrapper = mount(PluginPushDialog, { props: { open: false, plugin: plugin() }, global: { stubs: { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } } } })
    await wrapper.setProps({ open: true })
    await flushPromises()
    await wrapper.get('[data-testid="plugin-push-select-shown"]').trigger('click')
    await wrapper.get('[data-testid="plugin-push-next"]').trigger('click')
    await wrapper.get('[data-testid="plugin-push-confirm-button"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="plugin-push-result-pc-1"]').attributes('data-delivery')).toBe('queued')
    const followed = wrapper.get('[data-testid="plugin-push-command-pc-1"]').text()
    expect(followed).toMatch(/^Command c-old-ba/)
    expect(followed).toMatch(/matched by time/)
    expect(followed).not.toMatch(/queued by/)

    listed = [{ ...listed[0]!, status: 'delivered', deliveredAt: new Date().toISOString() }]
    await wrapper.get('[data-testid="plugin-push-refresh"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-push-result-pc-1"]').attributes('data-delivery')).toBe('delivered')
  })
})

describe('the plugins page offers the push to plugin managers only', () => {
  const page = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/plugins/index.vue'), 'utf8')
  it('mounts the push dialog from a row action, behind the page\'s PluginManagement gate', () => {
    expect(page).toContain('PluginPushDialog')
    expect(page).toContain('data-testid="plugin-push-open"')
    expect(page).toMatch(/usePageAccess\(canManagePlugins/)
  })
})
