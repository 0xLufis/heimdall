import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import { fleetPolicyAgentConfig, isOperationalAgentConfigKey } from '~/utils/agentConfigUpdatePolicy'
import { describeAgentConfigError } from '~/utils/agentCommandErrors'

/**
 * The telemetry configuration page's fleet-policy push (C1 follow-up of backend-09): since UPDATE_CONFIG takes trust
 * and transport anchors only from system administrators, the page sent the whole policy (backend URL, authentication,
 * encryption, PII switches, rules, the recipe) and got 403 for every agent from everyone else. It now sends the
 * operational agent settings only; a system administrator adds the anchors explicitly.
 */
const auth = vi.hoisted(() => ({ role: 'engineer' }))
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  const { ref: vueRef } = await import('vue')
  const { roleSatisfies } = await import('~~/shared/roles')
  return {
    ...actual,
    useAuthSession: () => ({
      user: vueRef({ id: 'u-1', name: 'Eva' }),
      userRole: vueRef(auth.role),
      canManageEndpoints: vueRef(roleSatisfies(auth.role, 'EndpointConfigManagement')),
      canExecuteRemote: vueRef(roleSatisfies(auth.role, 'RemoteExecution')),
      canAdministerSystem: vueRef(roleSatisfies(auth.role, 'SystemAdministration'))
    })
  }
})
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn() }) }))

const POLICY = {
  configSchemaVersion: '1.0.0', backendUrl: 'https://heimdall.plant.example:5001', authType: 'HeimdallCert', enforceHardwareBinding: true,
  spoolEncryptionMode: 'AES_256_GCM', telemetryPayloadEncryption: true, allowRemoteExecution: false, allowUnsignedCommands: false,
  piiScrubberStrictLevel: 'Strict', maxNetworkEgressBytesPerSec: 1048576, deltaEvaluationAlgorithm: 'xxHash64', deadbandTolerancePercentage: 1,
  maxSpoolDiskMb: 750, heartbeatIntervalSeconds: 15, assignedTemplateId: 'standard-factory-baseline', ouTagRules: []
} as const

describe('the agent configuration of a fleet-policy push', () => {
  it('holds the operational settings only, unless anchors are asked for', () => {
    const { config, summary, problems } = fleetPolicyAgentConfig(POLICY as any, false)
    expect(config).toEqual({ MaxSpoolDiskMb: 750, HeartbeatIntervalSeconds: 15 })
    expect(Object.keys(config).every(isOperationalAgentConfigKey)).toBe(true)
    expect(summary).toBe('offline spool limit 750 MB, supervisor check interval 15 s')
    expect(problems).toEqual([])

    const withAnchors = fleetPolicyAgentConfig(POLICY as any, true)
    expect(withAnchors.config).toEqual({
      MaxSpoolDiskMb: 750, HeartbeatIntervalSeconds: 15, BackendUrl: 'https://heimdall.plant.example:5001',
      SpoolEncryptionMode: 'AES_256_GCM', EnforceHardwareBinding: true, AllowRemoteExecution: false
    })
    expect(withAnchors.summary).toMatch(/security and transport settings$/)
    // Never the policy's own fields (rules, recipe), settings the agent no longer has, or authentication.
    // PiiScrubberStrictLevel left the agent (follow-up pii-strict-level): a policy that still holds it does not send it.
    for (const key of ['ouTagRules', 'assignedTemplate', 'assignedTemplateId', 'configSchemaVersion', 'deltaEvaluationAlgorithm', 'authType', 'AuthType',
      'PiiScrubberStrictLevel', 'piiScrubberStrictLevel']) {
      expect(withAnchors.config).not.toHaveProperty(key)
    }
  })

  it('leaves an empty ingestion URL out and refuses settings the agent would reject', () => {
    expect(fleetPolicyAgentConfig({ ...POLICY, backendUrl: '  ' } as any, true).config).not.toHaveProperty('BackendUrl')
    const broken = fleetPolicyAgentConfig({ ...POLICY, maxSpoolDiskMb: 0, heartbeatIntervalSeconds: 2.5 } as any, false)
    expect(broken.config).toEqual({})
    expect(broken.problems).toEqual(['Offline spool limit: The agent accepts 1 to 1048576 MB.', 'Supervisor check interval: Enter a whole number.'])
  })

  it('explains a 403 by the settings that need a system administrator', () => {
    expect(describeAgentConfigError({ statusCode: 403 }, { MaxSpoolDiskMb: 1, BackendUrl: 'x' })).toBe('Only system administrators change these agent settings remotely: BackendUrl. Nothing was queued.')
    expect(describeAgentConfigError({ statusCode: 403 }, { TrustedCaCertificatesPem: 'pem' })).toMatch(/only Heimdall's own trust bundle/)
    expect(describeAgentConfigError({ statusCode: 403 }, { MaxSpoolDiskMb: 1 })).toBe('You are not allowed to send this command to agents.')
    expect(describeAgentConfigError({ statusCode: 503 }, { BackendUrl: 'x' })).toMatch(/HEIMDALL_MASTER_PRIVATE_KEY/)
  })
})

describe('the telemetry configuration page', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  let dispatchAnswer: (clientPcId: string) => Promise<unknown>
  let configAnswer: () => Promise<unknown>
  const hosts = [
    { id: 'pc-1', hostname: 'IPC-L1-01', macAddress: '02:00:00:00:00:01', lastOnline: new Date().toISOString() },
    { id: 'pc-2', hostname: 'IPC-L1-02', macAddress: '02:00:00:00:00:02', lastOnline: new Date().toISOString() }
  ]

  beforeEach(() => {
    const states = new Map<string, any>()
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('useState', (key: string, init?: () => any) => {
      if (!states.has(key)) states.set(key, ref(init ? init() : undefined))
      return states.get(key)
    })
    dispatchAnswer = async () => ({ success: true })
    configAnswer = async () => (auth.role === 'system_admin' ? { ...POLICY } : null)
    fetchMock = vi.fn(async (url: string, options?: any) => {
      if (url === '/api/v1/ClientPc') return hosts
      if (url === '/api/telemetry/config') return configAnswer()
      if (url === '/api/telemetry/dispatch') return dispatchAnswer(options.body.clientPcId)
      return []
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => { vi.unstubAllGlobals() })

  const page = async (role: string) => {
    auth.role = role
    const { default: ConfigurePage } = await import('~/pages/dashboard/telemetry/configure.vue')
    const wrapper = mount(ConfigurePage)
    await flushPromises()
    return wrapper
  }
  const dispatches = () => fetchMock.mock.calls.filter(([url]) => url === '/api/telemetry/dispatch').map(([, options]) => options.body)
  const pushFirstHost = async (wrapper: Awaited<ReturnType<typeof page>>) => {
    const button = wrapper.findAll('button').find(b => b.text().includes('Push Config'))!
    await button.trigger('click')
    await flushPromises()
  }

  it('lets an endpoint manager push the operational settings, and shows no security settings', { timeout: 30000 }, async () => {
    const wrapper = await page('engineer')
    expect(wrapper.find('[data-testid="fleet-security-settings"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="fleet-security-settings-admin-only"]').text()).toMatch(/system administrators only/)
    await pushFirstHost(wrapper)
    expect(dispatches()).toEqual([{ clientPcId: 'pc-1', config: { MaxSpoolDiskMb: 500, HeartbeatIntervalSeconds: 10 } }])
    expect(wrapper.text()).toContain('Queued UPDATE_CONFIG for IPC-L1-01: offline spool limit 500 MB, supervisor check interval 10 s.')
  })

  it('sends the anchors only when a system administrator ticks them in', { timeout: 30000 }, async () => {
    const wrapper = await page('system_admin')
    expect(wrapper.find('[data-testid="fleet-security-settings"]').exists()).toBe(true)
    await pushFirstHost(wrapper)
    expect(dispatches()[0]).toEqual({ clientPcId: 'pc-1', config: { MaxSpoolDiskMb: 750, HeartbeatIntervalSeconds: 15 } })

    await wrapper.get('[data-testid="fleet-push-anchors"]').setValue(true)
    await pushFirstHost(wrapper)
    expect(dispatches()[1]!.config).toMatchObject({ BackendUrl: 'https://heimdall.plant.example:5001', AllowRemoteExecution: false })
    expect(dispatches()[1]!.config).not.toHaveProperty('PiiScrubberStrictLevel')
  })

  it('offers no delta evaluation algorithm: it is not an agent setting (follow-up configure-page-settings)', { timeout: 30000 }, async () => {
    const wrapper = await page('system_admin')
    expect(wrapper.text()).not.toMatch(/Delta Evaluation/)
    expect(wrapper.find('[aria-label="Delta Evaluation Algorithm"]').exists()).toBe(false)
    // Nor a PII scrubber level, which nothing read (follow-up pii-strict-level).
    expect(wrapper.find('[data-testid="fleet-security-settings"]').exists()).toBe(true)
    expect(wrapper.text()).not.toMatch(/PII & IP Scrubber/)
  })

  it('does not push settings the agent would reject', { timeout: 30000 }, async () => {
    const wrapper = await page('engineer')
    await wrapper.get('[data-testid="fleet-setting-maxSpoolDiskMb"]').setValue('0')
    expect(wrapper.get('[data-testid="fleet-setting-problem-maxSpoolDiskMb"]').text()).toMatch(/1 to 1048576/)
    await pushFirstHost(wrapper)
    expect(dispatches()).toEqual([])
  })

  it('reports a bulk push that was refused for some agents instead of claiming success', { timeout: 30000 }, async () => {
    dispatchAnswer = async (id) => {
      if (id === 'pc-2') throw Object.assign(new Error('403'), { statusCode: 403 })
      return { success: true }
    }
    const wrapper = await page('engineer')
    const pushAll = wrapper.findAll('button').find(b => b.text().includes('Push Entire Fleet'))!
    await pushAll.trigger('click')
    await flushPromises()
    expect(dispatches().map(d => d.clientPcId)).toEqual(['pc-1', 'pc-2'])
    expect(wrapper.text()).toContain('Queued UPDATE_CONFIG for 1 of 2 fleet controllers.')
    expect(wrapper.get('[data-testid="fleet-push-failures"]').text()).toContain('1 of 2 fleet controllers were not queued. First refusal - IPC-L1-02: You are not allowed to send this command to agents.')
  })

  describe('when the stored policy does not load', () => {
    const refused = () => Promise.reject(Object.assign(new Error('Forbidden'), { statusCode: 403 }))

    it('shows a technician the access-denied state instead of editable defaults', { timeout: 30000 }, async () => {
      configAnswer = refused
      const wrapper = await page('technician')
      expect(wrapper.find('[data-testid="telemetry-configure-forbidden"]').text()).toMatch(/You do not have access to this page.*system setting/)
      expect(wrapper.find('[data-testid="telemetry-rules"]').exists()).toBe(false)
      expect(wrapper.text()).not.toContain('Save Fleet Policy')
    })

    it('keeps node pushes for an endpoint manager but locks the rules with the reason', { timeout: 30000 }, async () => {
      configAnswer = refused
      const wrapper = await page('engineer')
      expect(wrapper.get('[data-testid="telemetry-policy-read-only"]').text()).toMatch(/Read only\..*system setting/)
      expect(wrapper.find('[data-testid="telemetry-rules"]').exists()).toBe(false)
      expect(wrapper.text()).not.toContain('Save Fleet Policy')
      expect(wrapper.findAll('button').some(b => b.text().includes('Push Config'))).toBe(true)
    })

    it('says so inline on any other failure and does not offer the defaults for saving', { timeout: 30000 }, async () => {
      configAnswer = () => Promise.reject(Object.assign(new Error('boom'), { statusCode: 502, data: { statusMessage: 'Backend unavailable' } }))
      const wrapper = await page('system_admin')
      expect(wrapper.get('[data-testid="telemetry-policy-load-error"]').text()).toContain('Backend unavailable')
      expect(wrapper.find('[data-testid="telemetry-rules"]').exists()).toBe(false)
      const save = wrapper.findAll('button').find(b => b.text().includes('Save Fleet Policy'))!
      expect(save.attributes('disabled')).toBeDefined()
    })
  })
})
