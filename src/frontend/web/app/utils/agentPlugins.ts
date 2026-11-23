/**
 * Agent plugins in the UI (backend `PluginController`, docs/architecture/AGENT_PLUGINS.md).
 *
 * A Lua plugin (`runtimeType: "Lua"`) runs inside the agent in its Lua sandbox: no OS confinement applies to it and
 * an agent never refuses it for its confinement level; its status reports `runtime: "lua"` and counters (`extra.lua`).
 * A process plugin declares its OS confinement in its signed manifest (`Confinement.Level`:
 * standard by default, strict, none). `POST /api/v1/plugin/inspect` reads a package without
 * registering it and says what that level and the capabilities imply; the agent reports what it
 * actually applied in the plugin's status (inventory component `plugin:<id>`, `extra.confinement`).
 */
import type { StatusTone } from '~/components/common/StatusBadge.vue'
import type { PluginConfigurationSchema } from '~/utils/pluginControl'

/** `PluginManifest` as the API returns it (camelCase), the fields the UI reads. */
export interface PluginManifest {
  pluginId: string
  name?: string
  version?: string
  description?: string
  entrypoint?: string
  runtimeType?: string
  targetOs?: string
  isSigned?: boolean
  createdUtc?: string
  manifestSchemaVersion?: number
  kind?: string | null
  capabilities?: string[] | null
  minAgentVersion?: string | null
  maxAgentVersion?: string | null
  confinement?: { level?: string | null } | null
  /** The settings the plugin accepts (`PluginConfigurationSchema`); the configure form of the client PC page is built from it. */
  configurationSchema?: PluginConfigurationSchema | null
}

/** `PluginConfinementSummary`: what a manifest's level and capabilities mean on an agent. */
export interface PluginConfinementSummary {
  /** `none` | `standard` | `strict` (the effective level). */
  level: string
  /** False when the manifest declares no level and the default (standard) applies. */
  declared: boolean
  /** `unrestricted` | `loopback` | `none`. */
  network: string
  /** Scopes of `fs.read`; `*` = anywhere. */
  readOnlyPaths: string[]
  /** Scopes of `fs.write`; `*` = anywhere the account may write. */
  writablePaths: string[]
  mayStartProcesses: boolean
  mayShowWindows: boolean
  /** The consequences in words, as the agent turns them into OS settings. */
  implies: string[]
}

/** `POST /api/v1/plugin/inspect`. */
export interface PluginInspection {
  manifest: PluginManifest
  /** Reasons the manifest would be refused at registration; empty when it is valid. */
  problems: string[]
  capabilities: string[]
  confinement: PluginConfinementSummary
  files: string[]
}

/** `POST /api/v1/plugin/signed` (201). */
export interface PluginRegistration {
  manifest: PluginManifest
  confinement: PluginConfinementSummary
  userSigner?: string | null
  serverSignature?: unknown
}

/** The user's detached signature envelope (scripts/sign-plugin.sh, scripts/Sign-HeimdallPlugin.ps1). */
export interface PluginSignatureEnvelope {
  format?: string
  algorithm?: string
  packageSha256?: string
  certificateChainPem?: string
  signature?: string
  signedAt?: string
  [key: string]: unknown
}

interface LevelInfo { label: string; tone: StatusTone; meaning: string }

const LEVELS: Record<string, LevelInfo> = {
  strict: {
    label: 'Strict',
    tone: 'ok',
    meaning: 'The whole file system is read-only except the plugin\'s own directories and its declared write paths; home directories, devices and kernel interfaces are closed.'
  },
  standard: {
    label: 'Standard',
    tone: 'info',
    meaning: 'System directories and other users\' data are read-only, the plugin gets a private temporary directory and no new privileges; the network follows its capabilities.'
  },
  none: {
    label: 'None (unconfined)',
    tone: 'bad',
    meaning: 'No OS confinement: the process can do what the agent\'s account can. It runs only on agents whose own configuration allows unconfined plugins.'
  }
}

export const DEFAULT_CONFINEMENT_LEVEL = 'standard'

/** The effective level of a manifest: its declared one, else the default (standard); unknown values count as the default. */
export function effectiveConfinementLevel(manifest: Pick<PluginManifest, 'confinement'> | null | undefined): string {
  const level = String(manifest?.confinement?.level ?? '').trim().toLowerCase()
  return level in LEVELS ? level : DEFAULT_CONFINEMENT_LEVEL
}

export function confinementLevelInfo(level: string | null | undefined): LevelInfo {
  return LEVELS[String(level ?? '').toLowerCase()] ?? { label: String(level || 'Unknown'), tone: 'neutral', meaning: '' }
}

const NETWORK: Record<string, string> = {
  unrestricted: 'Unrestricted',
  loopback: 'Local host only',
  none: 'None'
}
export const networkLabel = (network: string | null | undefined): string => NETWORK[String(network ?? '').toLowerCase()] ?? String(network || 'Unknown')

/** `*` reads as "anywhere"; an empty list as "none declared". */
export function pathsLabel(paths: readonly string[] | null | undefined, anywhere = 'Anywhere the account may'): string {
  if (!paths || paths.length === 0) return 'None declared'
  return paths.map(p => (p === '*' ? anywhere : p)).join(', ')
}

// ───────────────────────────────────────────────────────────────── applied confinement (agent status)

/** `confinement` of a process plugin's status: what the agent applied when it started the process. */
export interface AppliedConfinement {
  level?: string
  /** How it is applied: `systemd` (transient unit), `job-object` (Windows), `none`. */
  mechanism?: string
  applied?: boolean
  /** The agent's own AllowUnconfinedPlugins let the plugin run although the confinement could not be applied (or is `none`). */
  unconfinedByPolicy?: boolean
  /** systemd unit properties (Linux). */
  properties?: string[]
  /** Job object limits (Windows). */
  job?: Record<string, unknown>
  /** Declared restrictions this host does not enforce. */
  notEnforced?: string[]
  /** Why the plugin was not installed / started: the host cannot apply the declared confinement. */
  refusal?: string
}

/** The applied confinement in one status: applied, refused, unconfined by policy, or not applied. */
export function appliedConfinementState(confinement: AppliedConfinement | null | undefined): { label: string; tone: StatusTone } {
  if (!confinement) return { label: 'Not reported', tone: 'neutral' }
  // A Lua plugin runs inside the agent: its sandbox limits the script, no OS confinement applies (nothing to refuse).
  if (String(confinement.mechanism ?? '').toLowerCase() === 'lua-sandbox' && !confinement.refusal) return { label: 'Lua sandbox, no OS confinement', tone: 'info' }
  if (confinement.refusal) return { label: 'Refused: cannot be confined', tone: 'bad' }
  if (confinement.unconfinedByPolicy) return { label: 'Unconfined by agent policy', tone: 'warn' }
  if (confinement.applied) return { label: confinement.notEnforced?.length ? 'Applied, with gaps' : 'Applied', tone: confinement.notEnforced?.length ? 'warn' : 'ok' }
  return { label: 'Not applied', tone: 'warn' }
}

const MECHANISMS: Record<string, string> = {
  'lua-sandbox': 'Lua sandbox in the agent',
  systemd: 'systemd transient unit',
  'systemd-run': 'systemd transient unit',
  'job-object': 'Windows Job object',
  jobobject: 'Windows Job object',
  job: 'Windows Job object',
  none: 'None'
}
export const mechanismLabel = (mechanism: string | null | undefined): string =>
  MECHANISMS[String(mechanism ?? '').toLowerCase()] ?? String(mechanism || 'Not reported')

/** A plugin as an agent reports it (`PluginStatusReport`, inventory component `plugin:<id>`). */
export interface ReportedPlugin {
  pluginId: string
  name: string
  version: string
  previousVersion?: string | null
  kind: string
  isBuiltIn: boolean
  isSigned: boolean
  enabled: boolean
  /** Installed | Disabled | Starting | Running | BackingOff | Stopping | Stopped | Delegated | Failed. */
  state: string
  /** Unknown | Healthy | Unhealthy. */
  health: string
  healthDetail?: string | null
  detail?: string | null
  restarts: number
  lastError?: string | null
  capabilities: string[]
  /**
   * How the plugin runs, as the agent reports it (`runtime`): `process` (a supervised or per-run process), `lua` (a
   * script in the agent's Lua sandbox), `builtin` (compiled into the agent). Null when the agent did not report it
   * (agents from before the Lua runtime).
   */
  runtime: string | null
  /** A Lua plugin's counters (`extra.lua`); null for other runtimes or when not reported. */
  lua: LuaPluginCounters | null
  /**
   * What the agent applied to the plugin's process, as it reported it. Null when it reported nothing: built-in
   * plugins are not confined, and agents report it only for supervised service plugins (command plugins are
   * confined per run without a report), so null does not mean "not a separate process".
   */
  confinement: AppliedConfinement | null
}

/** `extra.lua` of a Lua plugin's status (docs/api/LUA_AGENT_API.md, section 6). */
export interface LuaPluginCounters {
  calls?: number
  errors?: number
  budgetOverruns?: number
  ticks?: number
  telemetrySamples?: number
  droppedSamples?: number
  droppedLogLines?: number
  deniedCalls?: number
  lastError?: string | null
  lastErrorUtc?: string | null
  lastTickUtc?: string | null
  lastRunUtc?: string | null
  lastCallMs?: number | null
}

/** The manifest declares the Lua runtime (`runtimeType: "Lua"`, case-insensitive): the plugin runs in the agent's Lua sandbox. */
export function isLuaPlugin(manifest: Pick<PluginManifest, 'runtimeType'> | null | undefined): boolean {
  return String(manifest?.runtimeType ?? '').trim().toLowerCase() === 'lua'
}

const RUNTIMES: Record<string, string> = { process: 'Process', lua: 'Lua (in the agent)', builtin: 'Built-in' }

/** How a reported plugin runs, in words; an agent that does not report it: built-in or "not reported". */
export function runtimeLabel(plugin: Pick<ReportedPlugin, 'runtime' | 'isBuiltIn'>): string {
  const runtime = String(plugin.runtime ?? '').toLowerCase()
  if (runtime) return RUNTIMES[runtime] ?? runtime
  return plugin.isBuiltIn ? 'Built-in' : 'Not reported'
}

/** A Lua plugin's counters in one line ("1204 calls · 1 error · 0 denied"), or '' without counters. */
export function luaCountersLine(lua: LuaPluginCounters | null | undefined): string {
  if (!lua) return ''
  const part = (n: number | undefined, one: string, many = `${one}s`) => (typeof n === 'number' ? `${n} ${n === 1 ? one : many}` : '')
  return [part(lua.calls, 'call'), part(lua.errors, 'error'), part(lua.budgetOverruns, 'budget overrun'), part(lua.deniedCalls, 'denied call')]
    .filter(Boolean).join(' · ')
}

export const PLUGIN_COMPONENT_PREFIX = 'plugin:'

const pick = (source: Record<string, unknown>, ...keys: string[]): unknown => {
  for (const key of keys) if (source[key] !== undefined && source[key] !== null) return source[key]
  return undefined
}

/**
 * The plugins among a client PC's reported components: inventory items named `plugin:<id>` whose
 * metadata is the agent's status report. Items without readable metadata still show (id from the
 * name, state unknown), so nothing the agent reported is hidden.
 */
export function reportedPlugins(items: ReadonlyArray<{ name?: string | null; metadata?: unknown }> | null | undefined): ReportedPlugin[] {
  const out: ReportedPlugin[] = []
  for (const item of items ?? []) {
    const name = String(item?.name ?? '')
    if (!name.startsWith(PLUGIN_COMPONENT_PREFIX)) continue
    const m = (item.metadata && typeof item.metadata === 'object' ? item.metadata : {}) as Record<string, unknown>
    const extra = (pick(m, 'extra', 'Extra') ?? {}) as Record<string, unknown>
    const confinement = (pick(extra, 'confinement', 'Confinement') ?? pick(m, 'confinement', 'Confinement')) as AppliedConfinement | undefined
    const id = String(pick(m, 'pluginId', 'PluginId') ?? name.slice(PLUGIN_COMPONENT_PREFIX.length))
    const runtime = pick(m, 'runtime', 'Runtime') ?? pick(extra, 'runtime', 'Runtime')
    const lua = pick(extra, 'lua', 'Lua')
    out.push({
      pluginId: id,
      name: String(pick(m, 'name', 'Name') ?? id),
      version: String(pick(m, 'version', 'Version') ?? ''),
      previousVersion: (pick(m, 'previousVersion', 'PreviousVersion') as string | undefined) ?? null,
      kind: String(pick(m, 'kind', 'Kind') ?? ''),
      isBuiltIn: pick(m, 'isBuiltIn', 'IsBuiltIn') === true,
      isSigned: pick(m, 'isSigned', 'IsSigned') === true,
      enabled: pick(m, 'enabled', 'Enabled') !== false,
      state: String(pick(m, 'state', 'State') ?? 'Unknown'),
      health: String(pick(m, 'health', 'Health') ?? 'Unknown'),
      healthDetail: (pick(m, 'healthDetail', 'HealthDetail') as string | undefined) ?? null,
      detail: (pick(m, 'detail', 'Detail') as string | undefined) ?? null,
      restarts: Number(pick(m, 'restarts', 'Restarts') ?? 0) || 0,
      lastError: (pick(m, 'lastError', 'LastError') as string | undefined) ?? null,
      capabilities: Array.isArray(pick(m, 'capabilities', 'Capabilities')) ? (pick(m, 'capabilities', 'Capabilities') as unknown[]).map(String) : [],
      runtime: typeof runtime === 'string' && runtime.trim() ? runtime.trim().toLowerCase() : null,
      lua: lua && typeof lua === 'object' ? lua as LuaPluginCounters : null,
      confinement: confinement && typeof confinement === 'object' ? confinement : null
    })
  }
  return out.sort((a, b) => a.name.localeCompare(b.name))
}

/** Run state and health of a reported plugin as one status. */
export function pluginRunState(plugin: Pick<ReportedPlugin, 'state' | 'health' | 'enabled'>): { label: string; tone: StatusTone } {
  const words = plugin.state.replace(/([a-z])([A-Z])/g, '$1 $2')
  switch (plugin.state) {
    case 'Running': return plugin.health === 'Unhealthy' ? { label: 'Running, unhealthy', tone: 'warn' } : { label: 'Running', tone: 'ok' }
    case 'Failed': return { label: 'Failed', tone: 'bad' }
    case 'BackingOff': return { label: 'Restarting after a failure', tone: 'warn' }
    case 'Disabled': return { label: 'Disabled', tone: 'neutral' }
    case 'Installed': return { label: 'Installed', tone: 'neutral' }
    case 'Stopped': return { label: 'Stopped', tone: 'neutral' }
    case 'Delegated': return { label: 'Runs in the desktop session', tone: 'info' }
    case 'Starting': case 'Stopping': return { label: words, tone: 'info' }
    default: return { label: words || 'Unknown', tone: 'neutral' }
  }
}

// ───────────────────────────────────────────────────────────────── upload helpers

/** Base64 of the file's bytes, exactly as stored (the signature covers these bytes). */
export async function fileToBase64(file: Blob): Promise<string> {
  const bytes = new Uint8Array(await file.arrayBuffer())
  let binary = ''
  const chunk = 0x8000
  for (let i = 0; i < bytes.length; i += chunk) binary += String.fromCharCode(...bytes.subarray(i, i + chunk))
  return btoa(binary)
}

/**
 * The signature envelope from the text of the `.sig.json` file the signing script wrote.
 * Throws with a readable reason when it is not an envelope.
 */
export function parseSignatureEnvelope(text: string): PluginSignatureEnvelope {
  let parsed: unknown
  try {
    parsed = JSON.parse(text)
  } catch {
    throw new Error('The signature file is not JSON. Choose the envelope the signing script wrote next to the package.')
  }
  const envelope = parsed as Record<string, unknown> | null
  const has = (key: string) => !!envelope && (typeof envelope[key] === 'string' || typeof envelope[key.charAt(0).toUpperCase() + key.slice(1)] === 'string')
  if (!envelope || typeof envelope !== 'object' || !has('signature') || !has('certificateChainPem')) {
    throw new Error('The signature file has no signature or certificate chain. Choose the envelope the signing script wrote, not the package.')
  }
  return envelope as PluginSignatureEnvelope
}
