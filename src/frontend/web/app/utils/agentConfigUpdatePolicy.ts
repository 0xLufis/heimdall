import type { FleetAgentPolicy } from '~/types/telemetry'

/**
 * Which agent settings a remote `UPDATE_CONFIG` (`POST /api/v1/AgentCommand/{clientPcId}/update-config`)
 * may change, and the settings the web app offers for it.
 *
 * {@link OPERATIONAL_AGENT_CONFIG_KEYS} mirrors `AgentConfigUpdatePolicy.OperationalKeys`
 * (src/backend/App.Backend.Api/Services/AgentConfigUpdatePolicy.cs): an endpoint manager
 * (EndpointConfigManagement) may change these. Every other key needs SystemAdministration and the backend
 * answers 403 naming it: trust and transport anchors (server key, trusted CAs, backend URL, authentication,
 * MQTT / TLS, plugin policy, directories, extension API, encryption and PII switches) and keys the agent does
 * not have. The trust bundle is the one exception: an endpoint manager may send exactly the backend's own
 * bundle (the command dialog's "Load Heimdall bundle").
 * tests/frontend/unit/AgentConfigUpdatePolicy.test.ts reads the C# list and fails when this one drifts from it.
 */
export const OPERATIONAL_AGENT_CONFIG_KEYS = [
  'HeartbeatIntervalSeconds', 'HardwarePollIntervalSeconds', 'SessionHeartbeatSeconds',
  'MaxSpoolDiskMb', 'MaxMemoryMb', 'MaxReportPayloadBytes', 'WatchdogEnabled',
  'RecipeWatchDirectories', 'RecipeChecksumAlgorithm',
  'PluginExecutionTimeoutSeconds', 'PluginRestartBackoffSeconds', 'PluginRestartBackoffMaxSeconds', 'PluginMaxConsecutiveFailures',
  'DefaultExtensionTtlSeconds', 'ExtensionPayloadMaxBytes',
  'Plugins', 'PlcDrivers'
] as const

export type OperationalAgentConfigKey = typeof OPERATIONAL_AGENT_CONFIG_KEYS[number]

/** The agent's trust bundle (`AgentConfigUpdatePolicy.TrustBundleKey`). */
export const TRUST_BUNDLE_CONFIG_KEY = 'TrustedCaCertificatesPem'

const OPERATIONAL_LOWER = new Set<string>(OPERATIONAL_AGENT_CONFIG_KEYS.map(key => key.toLowerCase()))

/** True for a key an endpoint manager may send; any case, as the backend and the agent compare them. */
export function isOperationalAgentConfigKey(key: string): boolean {
  return OPERATIONAL_LOWER.has(key.toLowerCase())
}

/**
 * The keys of a configuration patch that only a system administrator may send (the trust bundle not
 * included: the backend accepts it from endpoint managers when it is exactly its own bundle).
 */
export function restrictedAgentConfigKeys(config: Record<string, unknown>): string[] {
  return Object.keys(config).filter(key => !isOperationalAgentConfigKey(key) && key.toLowerCase() !== TRUST_BUNDLE_CONFIG_KEY.toLowerCase())
}

/**
 * A whole-number agent setting the web app can change, with the range the agent's validator accepts
 * (`AgentConfigValidator`; a value outside it makes the agent refuse the whole update) and its built-in
 * default (`AgentConfig`), which is shown as a hint and never sent unless the user enters it.
 */
export interface AgentNumberSetting {
  key: OperationalAgentConfigKey
  /** "Inventory refresh interval": for sentences ("inventory refresh interval 60 s"). */
  name: string
  /** "Inventory refresh interval (seconds)": for form labels. */
  label: string
  description: string
  unit: string
  min: number
  max: number
  agentDefault: number
}

export const AGENT_NUMBER_SETTINGS = {
  HardwarePollIntervalSeconds: {
    key: 'HardwarePollIntervalSeconds',
    name: 'Inventory refresh interval',
    label: 'Inventory refresh interval (seconds)',
    description: 'How long the agent reuses its hardware and operating system inventory before reading it again.',
    unit: 's',
    min: 1,
    max: 604_800,
    agentDefault: 30
  },
  PluginExecutionTimeoutSeconds: {
    key: 'PluginExecutionTimeoutSeconds',
    name: 'Plugin run timeout',
    label: 'Plugin run timeout (seconds)',
    description: 'How long one run of a command plugin may take before the agent stops it.',
    unit: 's',
    min: 1,
    max: 3600,
    agentDefault: 30
  },
  MaxSpoolDiskMb: {
    key: 'MaxSpoolDiskMb',
    name: 'Offline spool limit',
    label: 'Offline spool limit (MB)',
    description: 'Disk space for the reports the agent keeps while the backend cannot be reached; the oldest are dropped beyond it.',
    unit: 'MB',
    min: 1,
    max: 1_048_576,
    agentDefault: 500
  },
  HeartbeatIntervalSeconds: {
    key: 'HeartbeatIntervalSeconds',
    name: 'Supervisor check interval',
    label: 'Supervisor check interval (seconds)',
    description: 'How often the agent\'s watchdog checks its memory limit and sends pending crash reports (at least every 5 s; read when the agent starts).',
    unit: 's',
    min: 1,
    max: 86_400,
    agentDefault: 10
  }
} as const satisfies Partial<Record<OperationalAgentConfigKey, AgentNumberSetting>>

/**
 * The settings the agent command dialog offers for `UPDATE_CONFIG`. Each takes effect on the running agent:
 * the inventory cache, the plugin timeout and the spool limit are read again on every use.
 */
export const COMMAND_DIALOG_SETTINGS: readonly AgentNumberSetting[] = [
  AGENT_NUMBER_SETTINGS.HardwarePollIntervalSeconds,
  AGENT_NUMBER_SETTINGS.PluginExecutionTimeoutSeconds,
  AGENT_NUMBER_SETTINGS.MaxSpoolDiskMb
]

/** Null when `value` is a whole number the agent accepts for `setting`, otherwise what is wrong with it. */
export function agentNumberSettingProblem(setting: AgentNumberSetting, value: unknown): string | null {
  if (value === '' || value === null || value === undefined) return 'Enter a value.'
  if (typeof value !== 'number' || !Number.isInteger(value)) return 'Enter a whole number.'
  if (value < setting.min || value > setting.max) return `The agent accepts ${setting.min} to ${setting.max} ${setting.unit}.`
  return null
}

/** "offline spool limit 500 MB" */
export function describeAgentNumberSetting(setting: AgentNumberSetting, value: number): string {
  return `${setting.name.toLowerCase()} ${value} ${setting.unit}`
}

/**
 * The fleet policy's operational agent settings (telemetry configuration page): every endpoint manager pushes these.
 */
export const FLEET_POLICY_AGENT_SETTINGS = [
  { field: 'maxSpoolDiskMb', setting: AGENT_NUMBER_SETTINGS.MaxSpoolDiskMb },
  { field: 'heartbeatIntervalSeconds', setting: AGENT_NUMBER_SETTINGS.HeartbeatIntervalSeconds }
] as const satisfies ReadonlyArray<{ field: keyof FleetAgentPolicy; setting: AgentNumberSetting }>

/**
 * The fleet policy's trust and transport anchors and the agent setting each one is. Only system administrators may
 * push them (the backend refuses everyone else with 403), and only when they choose to. The policy's other fields are
 * not agent settings (rules, recipes, settings the agent no longer has) and are never sent.
 */
export const FLEET_POLICY_ANCHOR_SETTINGS = [
  { field: 'backendUrl', key: 'BackendUrl' },
  { field: 'spoolEncryptionMode', key: 'SpoolEncryptionMode' },
  { field: 'piiScrubberStrictLevel', key: 'PiiScrubberStrictLevel' },
  { field: 'enforceHardwareBinding', key: 'EnforceHardwareBinding' },
  { field: 'allowRemoteExecution', key: 'AllowRemoteExecution' }
] as const satisfies ReadonlyArray<{ field: keyof FleetAgentPolicy; key: string }>

export interface FleetPolicyAgentConfig {
  /** The `config` of the UPDATE_CONFIG: AgentConfig keys only. */
  config: Record<string, unknown>
  /** "offline spool limit 500 MB, supervisor check interval 10 s" (+ the anchors, when included). */
  summary: string
  /** Why the policy cannot be pushed as it is; empty when it can. */
  problems: string[]
}

/**
 * The agent configuration a fleet-policy push sends: the operational settings, and the trust and transport anchors
 * only with `includeAnchors` (a system administrator who chose to push them). An empty anchor is left out rather
 * than sent as empty.
 */
export function fleetPolicyAgentConfig(policy: Partial<FleetAgentPolicy>, includeAnchors: boolean): FleetPolicyAgentConfig {
  const config: Record<string, unknown> = {}
  const parts: string[] = []
  const problems: string[] = []
  for (const { field, setting } of FLEET_POLICY_AGENT_SETTINGS) {
    const value = policy[field]
    const problem = agentNumberSettingProblem(setting, value)
    if (problem) {
      problems.push(`${setting.name}: ${problem}`)
    } else {
      config[setting.key] = value
      parts.push(describeAgentNumberSetting(setting, value as number))
    }
  }
  if (includeAnchors) {
    let anchors = 0
    for (const { field, key } of FLEET_POLICY_ANCHOR_SETTINGS) {
      const value = policy[field]
      if (typeof value === 'boolean') config[key] = value
      else if (typeof value === 'string' && value.trim()) config[key] = value.trim()
      else continue
      anchors++
    }
    if (anchors) parts.push('security and transport settings')
  }
  return { config, summary: parts.join(', '), problems }
}
