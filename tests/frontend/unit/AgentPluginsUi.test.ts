import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h } from 'vue'
import {
  appliedConfinementState, confinementLevelInfo, effectiveConfinementLevel, fileToBase64, mechanismLabel, networkLabel,
  isLuaPlugin, luaCountersLine, parseSignatureEnvelope, pathsLabel, pluginRunState, reportedPlugins, runtimeLabel
} from '~/utils/agentPlugins'
import PluginConfinementSummary from '~/components/plugins/PluginConfinementSummary.vue'
import PluginAppliedConfinement from '~/components/plugins/PluginAppliedConfinement.vue'
import PluginRegisterDialog from '~/components/plugins/PluginRegisterDialog.vue'
import { navMenu } from '~/constants/menus'

/**
 * Plugin confinement in the UI (backend 27c6f9e / 61d2624): the inspect step before a plugin is
 * registered and countersigned, the declared confinement in the list, and what an agent reports it
 * applied (inventory component `plugin:<id>`).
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

const strict = {
  level: 'strict', declared: true, network: 'loopback', readOnlyPaths: ['C:\\Recipes'], writablePaths: [], mayStartProcesses: false, mayShowWindows: false,
  implies: [
    'No new privileges; private temporary directory; the operating system directories are read-only.',
    'Network: the local host only.',
    "File system: read-only except the plugin's own directories; home directories hidden unless declared.",
    'May not start further processes.',
    'Devices and kernel interfaces are closed.',
    'No access to the interactive desktop.'
  ]
}
const inspection = (overrides: Record<string, unknown> = {}) => ({
  manifest: { pluginId: 'spindle-monitor', name: 'Spindle monitor', version: '1.2.0', kind: 'Service', runtimeType: 'Python', targetOs: 'Linux', entrypoint: 'main.py', confinement: { level: 'strict' } },
  problems: [], capabilities: ['network.loopback', 'fs.read:C:\\Recipes', 'plc.read'], confinement: strict, files: ['main.py', 'lib/util.py'], ...overrides
})

describe('plugin confinement helpers', () => {
  it('reads the effective level: declared, else the confined default', () => {
    expect(effectiveConfinementLevel({ confinement: { level: 'Strict' } })).toBe('strict')
    expect(effectiveConfinementLevel({ confinement: null })).toBe('standard')
    expect(effectiveConfinementLevel({ confinement: { level: 'bogus' } })).toBe('standard')
    expect(confinementLevelInfo('none')).toMatchObject({ label: 'None (unconfined)', tone: 'bad' })
    expect(confinementLevelInfo('strict').tone).toBe('ok')
    expect(networkLabel('loopback')).toBe('Local host only')
    expect(pathsLabel([])).toBe('None declared')
    expect(pathsLabel(['*', '/var/data'], 'Anywhere')).toBe('Anywhere, /var/data')
    expect(mechanismLabel('systemd-run')).toBe('systemd transient unit')
    expect(mechanismLabel('job-object')).toBe('Windows Job object')
  })

  it('words what an agent applied: applied, gaps, unconfined by policy, refused', () => {
    expect(appliedConfinementState({ level: 'strict', mechanism: 'systemd-run', applied: true })).toEqual({ label: 'Applied', tone: 'ok' })
    expect(appliedConfinementState({ applied: true, notEnforced: ['x'] })).toEqual({ label: 'Applied, with gaps', tone: 'warn' })
    expect(appliedConfinementState({ applied: false, unconfinedByPolicy: true })).toEqual({ label: 'Unconfined by agent policy', tone: 'warn' })
    expect(appliedConfinementState({ applied: false, refusal: 'The agent does not run as root.' })).toEqual({ label: 'Refused: cannot be confined', tone: 'bad' })
    expect(appliedConfinementState({ applied: false }).label).toBe('Not applied')
    expect(appliedConfinementState(null).label).toBe('Not reported')
  })

  it('finds the plugins among a client PC\'s components and reads their status', () => {
    const plugins = reportedPlugins([
      { name: 'Software', metadata: { InstalledPackages: [] } },
      { name: 'plugin:kiosk-browser', metadata: { pluginId: 'kiosk-browser', name: 'Kiosk browser', version: '2.0.0', kind: 'Service', isBuiltIn: true, enabled: true, state: 'Delegated', health: 'Unknown', restarts: 0 } },
      {
        name: 'plugin:spindle-monitor',
        metadata: {
          pluginId: 'spindle-monitor', name: 'Spindle monitor', version: '1.2.0', previousVersion: '1.1.0', kind: 'Service', isSigned: true, state: 'Running', health: 'Healthy', restarts: 2,
          capabilities: ['plc.read'], extra: { confinement: { level: 'strict', mechanism: 'systemd-run', applied: true, unconfinedByPolicy: false, notEnforced: ["'May not start further processes' is not enforced on Linux"] } }
        }
      },
      { name: 'plugin:broken', metadata: null }
    ])
    expect(plugins.map(p => p.pluginId)).toEqual(['broken', 'kiosk-browser', 'spindle-monitor'])
    expect(plugins[2]).toMatchObject({ version: '1.2.0', previousVersion: '1.1.0', isSigned: true, restarts: 2, confinement: { level: 'strict', applied: true } })
    expect(plugins[1]!.confinement).toBeNull()
    expect(plugins[0]).toMatchObject({ name: 'broken', state: 'Unknown' })
    expect(pluginRunState(plugins[2]!)).toEqual({ label: 'Running', tone: 'ok' })
    expect(pluginRunState({ state: 'Running', health: 'Unhealthy', enabled: true }).label).toBe('Running, unhealthy')
    expect(pluginRunState({ state: 'BackingOff', health: 'Unknown', enabled: true }).tone).toBe('warn')
    expect(pluginRunState({ state: 'Failed', health: 'Unknown', enabled: true }).tone).toBe('bad')
    expect(reportedPlugins(null)).toEqual([])
  })

  it('reads the runtime and a Lua plugin\'s counters (API reference 6.3)', () => {
    const [lua, old, proc] = reportedPlugins([
      {
        name: 'plugin:a-spindle-power',
        metadata: {
          pluginId: 'a-spindle-power', name: 'A spindle power', runtime: 'lua', state: 'Running', health: 'Healthy',
          extra: { runtime: 'lua', confinement: { level: 'standard', mechanism: 'lua-sandbox', applied: true, unconfinedByPolicy: false, notEnforced: ['OS confinement (the Lua plugin runs inside the agent)'] },
            lua: { calls: 1204, errors: 1, budgetOverruns: 0, deniedCalls: 2, lastError: 'on_tick: Lua error', lastErrorUtc: '2026-11-23T08:00:00Z' } }
        }
      },
      { name: 'plugin:b-old', metadata: { pluginId: 'b-old', name: 'B old agent', state: 'Running' } },
      { name: 'plugin:c-proc', metadata: { pluginId: 'c-proc', name: 'C process', Runtime: 'Process', state: 'Running' } }
    ])
    expect(lua).toMatchObject({ runtime: 'lua', lua: { calls: 1204, deniedCalls: 2 } })
    expect(runtimeLabel(lua!)).toBe('Lua (in the agent)')
    expect(luaCountersLine(lua!.lua)).toBe('1204 calls · 1 error · 0 budget overruns · 2 denied calls')
    expect(appliedConfinementState(lua!.confinement)).toEqual({ label: 'Lua sandbox, no OS confinement', tone: 'info' })
    expect(mechanismLabel('lua-sandbox')).toBe('Lua sandbox in the agent')
    // An agent from before the Lua runtime reports none: nothing is claimed.
    expect(old).toMatchObject({ runtime: null, lua: null })
    expect(runtimeLabel(old!)).toBe('Not reported')
    expect(runtimeLabel({ runtime: null, isBuiltIn: true })).toBe('Built-in')
    expect(runtimeLabel(proc!)).toBe('Process')
    expect(luaCountersLine(null)).toBe('')
    expect(isLuaPlugin({ runtimeType: 'LUA' })).toBe(true)
    expect(isLuaPlugin({ runtimeType: 'Process' })).toBe(false)
  })

  it('reads the upload files: package bytes as Base64, the signature envelope as JSON', async () => {
    expect(await fileToBase64(new Blob(['{"manifest":{}}']))).toBe(btoa('{"manifest":{}}'))
    expect(parseSignatureEnvelope('{"signature":"abc","certificateChainPem":"-----BEGIN"}').signature).toBe('abc')
    expect(parseSignatureEnvelope('{"Signature":"abc","CertificateChainPem":"x"}')).toBeTruthy()
    expect(() => parseSignatureEnvelope('not json')).toThrow(/not JSON/)
    expect(() => parseSignatureEnvelope('{"manifest":{}}')).toThrow(/no signature or certificate chain/)
  })
})

describe('PluginConfinementSummary (declared)', () => {
  it('shows level, network, paths and the implies list', () => {
    const wrapper = mount(PluginConfinementSummary, { props: { confinement: strict } })
    expect(wrapper.get('[data-testid="plugin-confinement-level"]').text()).toBe('Strict')
    const text = wrapper.text()
    expect(text).toContain('declared in the manifest')
    expect(text).toMatch(/Network\s*Local host only/)
    expect(text).toMatch(/Declared read paths\s*C:\\Recipes/)
    expect(text).toMatch(/Declared write paths\s*None declared/)
    expect(text).toMatch(/Further processes\s*May not start them/)
    expect(wrapper.get('[data-testid="plugin-confinement-implies"]').findAll('li').map(li => li.text())).toEqual(strict.implies)
    expect(wrapper.find('[data-testid="plugin-confinement-none"]').exists()).toBe(false)
  })

  it('warns about an unconfined plugin and says when the level is the default', () => {
    const none = mount(PluginConfinementSummary, { props: { confinement: { ...strict, level: 'none', implies: ['No OS confinement: the process can do what the agent\'s account can.'] } } })
    expect(none.get('[data-testid="plugin-confinement-none"]').text()).toMatch(/without OS confinement/)
    const standard = mount(PluginConfinementSummary, { props: { confinement: { ...strict, level: 'standard', declared: false } } })
    expect(standard.text()).toContain('not declared: the default applies')
  })
})

describe('PluginAppliedConfinement (reported by the agent)', () => {
  it('shows level, mechanism and what is not enforced', () => {
    const wrapper = mount(PluginAppliedConfinement, { props: { confinement: { level: 'strict', mechanism: 'systemd-run', applied: true, notEnforced: ['Process limit is not enforced on Linux'] } } })
    expect(wrapper.text()).toMatch(/Applied, with gaps\s*Strict · systemd transient unit/)
    expect(wrapper.get('[data-testid="plugin-not-enforced"]').text()).toContain('Process limit is not enforced on Linux')
  })

  it('shows the refusal and the agent policy', () => {
    const refused = mount(PluginAppliedConfinement, { props: { confinement: { level: 'strict', mechanism: 'none', applied: false, refusal: 'The agent does not run as root, so the systemd unit cannot be started.' } } })
    expect(refused.attributes('data-applied')).toBe('Refused: cannot be confined')
    expect(refused.get('[data-testid="plugin-confinement-refusal"]').text()).toMatch(/does not run as root/)
    const policy = mount(PluginAppliedConfinement, { props: { confinement: { level: 'none', mechanism: 'none', applied: false, unconfinedByPolicy: true } } })
    expect(policy.get('[data-testid="plugin-unconfined-by-policy"]').text()).toMatch(/AllowUnconfinedPlugins/)
  })

  it('claims nothing for an installed plugin whose confinement the agent did not report (review ui-11)', () => {
    // Command plugins are confined per run, but agents report a confinement only for supervised service plugins.
    const unreported = mount(PluginAppliedConfinement, { props: { confinement: null } })
    expect(unreported.text()).toBe('Not reported')
    expect(unreported.attributes('data-applied')).toBe('not-reported')
    expect(mount(PluginAppliedConfinement, { props: { confinement: null, builtIn: false, compact: true } }).text()).toBe('Not reported')
    // A built-in plugin is compiled into the agent: no plugin confinement applies.
    expect(mount(PluginAppliedConfinement, { props: { confinement: null, builtIn: true } }).text()).toBe('Built into the agent')
    for (const builtIn of [true, false]) {
      expect(mount(PluginAppliedConfinement, { props: { confinement: null, builtIn } }).text()).not.toContain('Not a separate process')
    }
  })
})

describe('PluginRegisterDialog: inspect before register', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  let inspectAnswer: Record<string, unknown>
  beforeEach(() => {
    inspectAnswer = inspection()
    fetchMock = vi.fn((url: string, options?: any) => {
      if (url === '/api/v1/Plugin/inspect') return Promise.resolve(inspectAnswer)
      if (url === '/api/v1/Plugin/signed') return Promise.resolve({ manifest: (inspectAnswer as any).manifest, confinement: (inspectAnswer as any).confinement, userSigner: 'verified', serverSignature: {} })
      return Promise.reject(new Error(`unexpected ${options?.method} ${url}`))
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => vi.unstubAllGlobals())

  const PACKAGE = '{"manifest":{"pluginId":"spindle-monitor"},"files":{"main.py":"print(1)"}}'
  const choose = async (wrapper: ReturnType<typeof mount>, withSignature = true) => {
    const pkg = wrapper.get('[data-testid="plugin-package-input"]')
    Object.defineProperty(pkg.element, 'files', { value: [new File([PACKAGE], 'spindle-monitor.json')] })
    await pkg.trigger('change')
    if (withSignature) {
      const sig = wrapper.get('[data-testid="plugin-signature-input"]')
      Object.defineProperty(sig.element, 'files', { value: [new File(['{"signature":"c2ln","certificateChainPem":"PEM","packageSha256":"ab"}'], 'spindle-monitor.sig.json')] })
      await sig.trigger('change')
      await flushPromises()
    }
  }
  const open = async () => {
    const wrapper = mount(PluginRegisterDialog, { props: { open: false } })
    await wrapper.setProps({ open: true })
    return wrapper
  }

  it('inspects first (nothing stored), shows the declared confinement, then registers and countersigns', async () => {
    const wrapper = await open()
    expect(wrapper.get('[data-testid="plugin-inspect"]').attributes('disabled')).toBeDefined()
    await choose(wrapper)
    await wrapper.get('[data-testid="plugin-inspect"]').trigger('click')
    await flushPromises()

    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/Plugin/inspect', { method: 'POST', body: { packageBase64: btoa(PACKAGE) } })
    expect(wrapper.get('[data-testid="plugin-register-dialog"]').attributes('data-step')).toBe('review')
    expect(wrapper.get('[data-testid="plugin-confinement-level"]').text()).toBe('Strict')
    expect(wrapper.get('[data-testid="plugin-confinement-implies"]').findAll('li')).toHaveLength(6)
    expect(wrapper.get('[data-testid="plugin-capabilities"]').findAll('li').map(li => li.text())).toEqual(['network.loopback', 'fs.read:C:\\Recipes', 'plc.read'])
    expect(wrapper.get('[data-testid="plugin-files"]').text()).toContain('lib/util.py')
    expect(wrapper.get('[data-testid="plugin-inspection"]').text()).toMatch(/Plugin id\s*spindle-monitor/)

    await wrapper.get('[data-testid="plugin-register"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenLastCalledWith('/api/v1/Plugin/signed', {
      method: 'POST', body: { packageBase64: btoa(PACKAGE), signature: { signature: 'c2ln', certificateChainPem: 'PEM', packageSha256: 'ab' } }
    })
    expect(wrapper.get('[data-testid="plugin-registered"]').text()).toMatch(/Spindle monitor 1\.2\.0 is registered and countersigned by the server; your signature was verified/)
    expect(wrapper.get('[data-testid="plugin-registered"]').find('[data-testid="plugin-confinement-level"]').text()).toBe('Strict')
    expect(wrapper.emitted('registered')).toHaveLength(1)
  })

  it('a manifest with problems cannot be registered', async () => {
    inspectAnswer = inspection({ problems: ["Confinement.Level 'paranoid' is not one of: none, standard, strict.", 'Entrypoint is required.'] })
    const wrapper = await open()
    await choose(wrapper)
    await wrapper.get('[data-testid="plugin-inspect"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-problems"]').findAll('li')).toHaveLength(2)
    expect(wrapper.get('[data-testid="plugin-register"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-testid="plugin-register-blocked"]').text()).toMatch(/manifest has problems/)
  })

  it('inspecting works without a signature; registering needs one, and an unconfined plugin needs a confirmation', async () => {
    inspectAnswer = inspection({ confinement: { ...strict, level: 'none', declared: true, implies: ['No OS confinement.'] } })
    const wrapper = await open()
    await choose(wrapper, false)
    await wrapper.get('[data-testid="plugin-inspect"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-register-blocked"]').text()).toMatch(/Choose the signature envelope/)
    expect(wrapper.get('[data-testid="plugin-register"]').attributes('disabled')).toBeDefined()

    const signed = await open()
    await choose(signed)
    await signed.get('[data-testid="plugin-inspect"]').trigger('click')
    await flushPromises()
    expect(signed.get('[data-testid="plugin-confinement-none"]').exists()).toBe(true)
    expect(signed.get('[data-testid="plugin-register"]').attributes('disabled')).toBeDefined()
    await signed.get('[data-testid="plugin-unconfined-ack"] input').setValue(true)
    expect(signed.get('[data-testid="plugin-register"]').attributes('disabled')).toBeUndefined()
  })

  it('shows the server\'s reason when the package or the signature is refused', async () => {
    const wrapper = await open()
    await choose(wrapper)
    fetchMock.mockImplementationOnce(() => Promise.reject({ statusCode: 400, data: { message: 'PackageBase64 is not a plugin package: unexpected token.' } }))
    await wrapper.get('[data-testid="plugin-inspect"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-register-error"]').text()).toMatch(/not a plugin package/)
    expect(wrapper.get('[data-testid="plugin-register-dialog"]').attributes('data-step')).toBe('choose')

    await wrapper.get('[data-testid="plugin-inspect"]').trigger('click')
    await flushPromises()
    fetchMock.mockImplementationOnce(() => Promise.reject({ statusCode: 403, data: { message: 'The signing certificate does not belong to the calling user.' } }))
    await wrapper.get('[data-testid="plugin-register"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-register-error"]').text()).toMatch(/does not belong to the calling user/)
    expect(wrapper.emitted('registered')).toBeUndefined()
  })
})

describe('where plugins appear', () => {
  const source = (file: string) => fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app', file), 'utf-8')

  it('the sidebar entry needs plugin management, which the plant director does not hold', () => {
    const item = navMenu.flatMap(g => g.items).find(i => i.link === '/dashboard/plugins') as { requiredCapability?: string; requiredTooltip?: string }
    expect(item.requiredCapability).toBe('canManagePlugins')
    // The roles of the PluginManagement policy, named (UI review r8 B4: the sentence about the Plant Director confused other roles).
    expect(item.requiredTooltip).toMatch(/^Requires one of these roles to register and push agent plugins: System Administrator/)
    expect(item.requiredTooltip).not.toMatch(/Plant Director/)
  })

  it('the plugins page lists the declared confinement and decides access in the browser', () => {
    const page = source('pages/dashboard/plugins/index.vue')
    expect(page).toMatch(/usePageAccess\(canManagePlugins/)
    expect(page).toMatch(/key: 'confinement', label: 'Declared confinement'/)
    expect(page).toMatch(/<PluginRegisterDialog v-model:open="registering"/)
  })

  it('the client PC page has a Plugins section with the applied confinement and an honest empty state', () => {
    const page = source('pages/dashboard/clients/[id].vue')
    expect(page).toMatch(/reportedPlugins\(controller\.value\?\.inventoryItems/)
    expect(page).toMatch(/<PluginAppliedConfinement :confinement="row\.confinement" :built-in="row\.isBuiltIn" compact \/>/)
    expect(page).toMatch(/title="The agent has not reported any plugin\."/)
    // Plugin components no longer show as rows of the hardware table.
    expect(page).toMatch(/startsWith\(PLUGIN_COMPONENT_PREFIX\)\)\.map/)
  })
})
