import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, nextTick } from 'vue'
import {
  AGENT_NUMBER_SETTINGS, COMMAND_DIALOG_SETTINGS, OPERATIONAL_AGENT_CONFIG_KEYS,
  agentNumberSettingProblem, isOperationalAgentConfigKey, restrictedAgentConfigKeys
} from '~/utils/agentConfigUpdatePolicy'
import { TRUST_BUNDLE_CONFIG_KEY } from '~/utils/agentTrustBundle'

/**
 * What a remote UPDATE_CONFIG may change (review ui-08 and the fleet-policy follow-up of backend-09): the web
 * app's list of operational keys mirrors the backend's AgentConfigUpdatePolicy, the settings it offers are real
 * AgentConfig properties with the agent validator's ranges, and the command dialog never sends a key the agent
 * does not have (it sent `SamplingIntervalSeconds` by default, which the agent stored and ignored).
 */
const repoRoot = path.resolve(__dirname, '../../..')
const read = (relative: string) => fs.readFileSync(path.join(repoRoot, relative), 'utf-8')
const int = (text: string) => Number(text.replace(/_/g, ''))

/** `OperationalKeys = new HashSet<string>(...) { "A", "B", ... };` -> ['A', 'B', ...] */
function backendOperationalKeys(): string[] {
  const source = read('src/backend/Heimdall.Backend.Api/Services/AgentConfigUpdatePolicy.cs')
  const m = source.match(/OperationalKeys\s*=\s*new HashSet<string>\([^)]*\)\s*\{([\s\S]*?)\};/)
  if (!m) throw new Error('AgentConfigUpdatePolicy.cs has no OperationalKeys set')
  return [...m[1]!.replace(/\/\/.*$/gm, '').matchAll(/"(\w+)"/g)].map(k => k[1]!)
}

/** `public int Name { get; set; } = 30;` in AgentConfig -> { Name: 30 } (whole-number properties only). */
function agentConfigIntDefaults(): Record<string, number> {
  const source = read('src/agent/Heimdall.Agent.Daemon/ConfigurationService.cs')
  const body = source.slice(source.indexOf('public class AgentConfig'))
  const defaults: Record<string, number> = {}
  for (const m of body.matchAll(/public int (\w+) \{ get; set; \} = ([\d_]+);/g)) defaults[m[1]!] ??= int(m[2]!)
  return defaults
}

/** `Range(issues, repair, nameof(AgentConfig.Name), config.Name, min, max, ...)` -> { Name: [min, max] } */
function agentValidatorRanges(): Record<string, [number, number]> {
  const source = read('src/agent/Heimdall.Agent.Daemon/Configuration/AgentConfigValidator.cs')
  const ranges: Record<string, [number, number]> = {}
  for (const m of source.matchAll(/Range\(issues, repair, nameof\(AgentConfig\.(\w+)\),\s*config\.\w+,\s*([\d_]+),\s*([\d_]+),/g)) {
    ranges[m[1]!] = [int(m[2]!), int(m[3]!)]
  }
  return ranges
}

describe('the operational agent settings', () => {
  it('mirror the backend allow-list (without SamplingIntervalSeconds, which no agent has)', () => {
    const backend = backendOperationalKeys()
    expect(backend.length).toBeGreaterThan(10)
    const expected = backend.filter(k => k.toLowerCase() !== 'samplingintervalseconds').sort()
    expect([...OPERATIONAL_AGENT_CONFIG_KEYS].sort()).toEqual(expected)
    expect(OPERATIONAL_AGENT_CONFIG_KEYS.map(k => k.toLowerCase())).not.toContain('samplingintervalseconds')
  })

  it('compares keys in any case and leaves the trust bundle to the backend', () => {
    expect(isOperationalAgentConfigKey('hardwarepollintervalseconds')).toBe(true)
    expect(isOperationalAgentConfigKey('BackendUrl')).toBe(false)
    expect(isOperationalAgentConfigKey('SamplingIntervalSeconds')).toBe(false)
    expect(restrictedAgentConfigKeys({ maxSpoolDiskMb: 1, backendUrl: 'x', [TRUST_BUNDLE_CONFIG_KEY]: 'pem', ouTagRules: [] }))
      .toEqual(['backendUrl', 'ouTagRules'])
  })

  it('offers only real AgentConfig settings, with the agent validator\'s ranges and the agent\'s defaults', () => {
    const defaults = agentConfigIntDefaults()
    const ranges = agentValidatorRanges()
    for (const setting of Object.values(AGENT_NUMBER_SETTINGS)) {
      expect(isOperationalAgentConfigKey(setting.key), setting.key).toBe(true)
      expect(defaults[setting.key], `${setting.key} default`).toBe(setting.agentDefault)
      expect(ranges[setting.key], `${setting.key} range`).toEqual([setting.min, setting.max])
    }
    expect(COMMAND_DIALOG_SETTINGS.map(s => s.key)).toEqual(['HardwarePollIntervalSeconds', 'PluginExecutionTimeoutSeconds', 'MaxSpoolDiskMb'])
  })

  it('accepts only whole numbers inside the agent\'s range', () => {
    const poll = AGENT_NUMBER_SETTINGS.HardwarePollIntervalSeconds
    expect(agentNumberSettingProblem(poll, 120)).toBeNull()
    expect(agentNumberSettingProblem(poll, '')).toMatch(/Enter a value/)
    expect(agentNumberSettingProblem(poll, 1.5)).toMatch(/whole number/)
    expect(agentNumberSettingProblem(poll, '30')).toMatch(/whole number/)
    expect(agentNumberSettingProblem(poll, 0)).toMatch(/1 to 604800/)
    expect(agentNumberSettingProblem(poll, 604_801)).toMatch(/1 to 604800/)
  })
})

vi.mock('~/components/ui/dialog', () => {
  const pass = (name: string, tag = 'div') => defineComponent({ name, inheritAttrs: false, setup: (_p, { slots, attrs }) => () => h(tag, attrs, slots.default?.()) })
  return {
    Dialog: defineComponent({ name: 'Dialog', props: ['open'], emits: ['update:open'], setup: (p, { slots }) => () => (p.open ? h('div', { 'data-dialog': '' }, slots.default?.()) : null) }),
    DialogContent: pass('DialogContent'), DialogHeader: pass('DialogHeader'), DialogTitle: pass('DialogTitle', 'h2'), DialogDescription: pass('DialogDescription', 'p')
  }
})
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  const { ref } = await import('vue')
  const session = { user: ref({ id: 'u-1', name: 'Eva' }), userRole: ref('engineer'), canManageEndpoints: ref(true), canExecuteRemote: ref(true) }
  return { ...actual, useAuthSession: () => session }
})

import ControllerCommandModal from '~/components/controllers/ControllerCommandModal.vue'

describe('the agent command dialog', () => {
  const controller = { id: 'pc-1', hostname: 'IPC-L1-03', name: 'IPC-L1-03' } as any
  let fetchMock: ReturnType<typeof vi.fn>

  beforeEach(() => {
    fetchMock = vi.fn(async () => ({ message: 'queued' }))
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => { vi.unstubAllGlobals() })

  const open = async () => {
    const wrapper = mount(ControllerCommandModal, { props: { controller, open: true } })
    await flushPromises()
    return wrapper
  }
  const submit = (wrapper: Awaited<ReturnType<typeof open>>) => wrapper.get('form').trigger('submit')

  it('queues nothing by default and offers no sampling rate', async () => {
    const wrapper = await open()
    expect(wrapper.text()).not.toMatch(/Sampling/i)
    expect(wrapper.find('[data-testid="config-nothing-chosen"]').exists()).toBe(true)
    expect(wrapper.get('button[type="submit"]').attributes('disabled')).toBeDefined()
    await submit(wrapper)
    await flushPromises()
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('sends exactly the ticked real setting', async () => {
    const wrapper = await open()
    await wrapper.get('[data-testid="config-set-HardwarePollIntervalSeconds"]').setValue(true)
    // Ticked without a value: nothing to send yet.
    expect(wrapper.get('[data-testid="config-problem-HardwarePollIntervalSeconds"]').text()).toMatch(/Enter a value/)
    expect(wrapper.get('button[type="submit"]').attributes('disabled')).toBeDefined()
    await wrapper.get('[data-testid="config-value-HardwarePollIntervalSeconds"]').setValue('120')
    await nextTick()
    expect(wrapper.get('button[type="submit"]').attributes('disabled')).toBeUndefined()
    await submit(wrapper)
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledTimes(1)
    const [url, options] = fetchMock.mock.calls[0]!
    expect(url).toBe('/api/proxy/AgentCommand/pc-1/update-config')
    expect(options).toMatchObject({ method: 'POST', body: { config: { HardwarePollIntervalSeconds: 120 } } })
    expect(Object.keys(options.body.config)).toEqual(['HardwarePollIntervalSeconds'])
  })

  it('refuses a value the agent would reject', async () => {
    const wrapper = await open()
    await wrapper.get('[data-testid="config-set-PluginExecutionTimeoutSeconds"]').setValue(true)
    await wrapper.get('[data-testid="config-value-PluginExecutionTimeoutSeconds"]').setValue('7200')
    await nextTick()
    expect(wrapper.get('[data-testid="config-problem-PluginExecutionTimeoutSeconds"]').text()).toMatch(/1 to 3600/)
    expect(wrapper.get('button[type="submit"]').attributes('disabled')).toBeDefined()
    await submit(wrapper)
    await flushPromises()
    expect(fetchMock).not.toHaveBeenCalled()
  })
})

describe('the agent command dialog between openings (review ui-09)', () => {
  const pcA = { id: 'pc-a', hostname: 'IPC-A', name: 'IPC-A' } as any
  const pcB = { id: 'pc-b', hostname: 'IPC-B', name: 'IPC-B' } as any
  afterEach(() => { vi.useRealTimers(); vi.unstubAllGlobals() })

  const queueFor = async (wrapper: ReturnType<typeof mount>) => {
    await wrapper.get('[data-testid="config-set-MaxSpoolDiskMb"]').setValue(true)
    await wrapper.get('[data-testid="config-value-MaxSpoolDiskMb"]').setValue('800')
    await wrapper.get('form').trigger('submit')
  }

  it('opens without the last command\'s banner, for another PC or the same one', async () => {
    let fail = false
    vi.stubGlobal('$fetch', vi.fn(async () => { if (fail) throw Object.assign(new Error('503'), { statusCode: 503 }); return { message: 'queued' } }))
    const wrapper = mount(ControllerCommandModal, { props: { controller: pcA, open: true } })
    await queueFor(wrapper)
    await flushPromises()
    expect(wrapper.text()).toContain('Command queued')
    expect(wrapper.emitted('submitted')).toHaveLength(1)

    await wrapper.setProps({ open: false })
    await wrapper.setProps({ controller: pcB, open: true })
    expect(wrapper.text()).toContain('Target Node: IPC-B')
    expect(wrapper.text()).not.toContain('Command queued')

    fail = true
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.text()).toMatch(/Command signing is unavailable/)
    await wrapper.setProps({ open: false })
    await wrapper.setProps({ open: true })
    expect(wrapper.text()).not.toMatch(/Command signing is unavailable/)
  })

  it('the auto-close of a queued command does not close the dialog opened next', async () => {
    vi.useFakeTimers()
    vi.stubGlobal('$fetch', vi.fn(async () => ({ message: 'queued' })))
    const wrapper = mount(ControllerCommandModal, { props: { controller: pcA, open: true } })
    await queueFor(wrapper)
    await flushPromises()
    // Closed with X right away, then opened for another PC within the 1.5 s.
    await wrapper.setProps({ open: false })
    await wrapper.setProps({ controller: pcB, open: true })
    vi.advanceTimersByTime(2000)
    expect(wrapper.emitted('update:open')).toBeUndefined()

    // Left open, a queued command still closes its own dialog.
    await queueFor(wrapper)
    await flushPromises()
    vi.advanceTimersByTime(1500)
    expect(wrapper.emitted('update:open')).toEqual([[false]])
  })

  it('a command answered after the dialog moved on shows nothing there', async () => {
    let answer!: (v: unknown) => void
    vi.stubGlobal('$fetch', vi.fn(() => new Promise(resolve => { answer = resolve })))
    const wrapper = mount(ControllerCommandModal, { props: { controller: pcA, open: true } })
    await queueFor(wrapper)
    await wrapper.setProps({ open: false })
    await wrapper.setProps({ controller: pcB, open: true })
    answer({ message: 'queued' })
    await flushPromises()
    expect(wrapper.text()).not.toContain('Command queued')
    expect(wrapper.get('button[type="submit"]').text()).toBe('Queue Command')
    // The page still refreshes its command list.
    expect(wrapper.emitted('submitted')).toHaveLength(1)
  })
})
