/**
 * Pushing a registered plugin to agents (`POST /api/v1/plugin/{id}/push/agent/{clientPcId}`).
 *
 * What the server does: it queues a signed INSTALL_PLUGIN command for the client PC. The agent
 * receives it with its next system report ("delivered") and then reports the command's outcome: the
 * command list shows it `completed` (the agent ran the install) or `failed` with the agent's reason.
 * Agents older than that report stay "delivered". Only the plugin status the agent reports afterwards
 * (inventory component `plugin:<id>`) says what is installed. The words here keep those apart.
 *
 * Whether an agent can apply the confinement a plugin declares is decided on the agent
 * (docs/architecture/AGENT_PLUGINS.md, "Fail closed"). From what the server knows the UI can only
 * say where the documented rules already predict a refusal, and where the agent itself reported one.
 */
import type { StatusTone } from '~/components/common/StatusBadge.vue'
import { effectiveConfinementLevel, isLuaPlugin, reportedPlugins, type PluginManifest, type ReportedPlugin } from '~/utils/agentPlugins'
import { ORGANIZATIONLESS_CONTROL_HINT, mayControlClientPc } from '~/utils/organizationlessControl'

/** A client PC as the push dialog needs it (a subset of `IndustrialController`). */
export interface PushTarget {
  id: string
  name?: string
  displayName?: string
  hostname?: string
  osVersion?: string
  machineIdentifier?: string
  /** Null: no organisation (system administrators only push to it); undefined: not known. */
  organizationId?: string | null
  lastOnline?: string | null
  inventoryItems?: ReadonlyArray<{ name?: string | null; metadata?: unknown }>
}

export const pushTargetName = (target: PushTarget): string => target.displayName || target.name || target.hostname || target.id

export type HostFamily = 'windows' | 'linux' | 'unknown'
export function hostFamily(osVersion: string | null | undefined): HostFamily {
  const os = String(osVersion ?? '').toLowerCase()
  if (os.includes('windows')) return 'windows'
  if (/linux|ubuntu|debian|fedora|centos|red hat|rhel|suse|arch/.test(os)) return 'linux'
  return 'unknown'
}

/**
 * - `refuses`: by the documented rules, or by the agent's own report, this agent refuses the plugin
 *   unless its `AllowUnconfinedPlugins` is set;
 * - `unconfined`: the same case on an agent that has shown it runs unconfined plugins: it will
 *   install, without the declared confinement;
 * - `confines`: the agent reports a confinement it applied to another plugin and no rule predicts a refusal;
 * - `sandbox`: a Lua plugin: it runs in the agent's Lua sandbox, no OS confinement applies, nothing to refuse for;
 * - `unknown`: nothing reported yet that tells.
 */
export type ConfinementOutlook = 'refuses' | 'unconfined' | 'confines' | 'sandbox' | 'unknown'

export interface PushTargetAssessment {
  /** What the agent reports for this plugin id now; null when it reports none. */
  reported: ReportedPlugin | null
  outlook: ConfinementOutlook
  /** Why, in a sentence; empty for `unknown` without anything to say. */
  reason: string
  /**
   * False when the server will not queue a command for it: the client PC never reported a machine identifier (nothing
   * to sign for), or it has no organisation and the caller is not a system administrator.
   */
  canReceive: boolean
  /** Why it cannot receive the push; empty when it can. */
  blockedReason: string
}

const NO_MACHINE_IDENTIFIER = 'Has not reported a machine identifier yet: the server cannot sign a command for it.'

export const CONFINEMENT_OUTLOOK_INFO: Record<ConfinementOutlook, { label: string; tone: StatusTone }> = {
  refuses: { label: 'Will refuse', tone: 'warn' },
  unconfined: { label: 'Runs unconfined', tone: 'warn' },
  confines: { label: 'Can confine', tone: 'ok' },
  sandbox: { label: 'Lua sandbox', tone: 'info' },
  unknown: { label: 'Not known yet', tone: 'neutral' }
}

function predictedRefusal(plugin: Pick<PluginManifest, 'confinement' | 'capabilities'>, family: HostFamily): string {
  const level = effectiveConfinementLevel(plugin)
  if (level === 'none') return 'The plugin declares no confinement, which agents accept only with AllowUnconfinedPlugins in their own agent.json.'
  if (family !== 'windows') return ''
  if (level === 'strict') return 'Windows agents cannot apply strict confinement (it needs a low-privilege account or an AppContainer).'
  // Schema-1 manifests carry no capability list: what they may do is decided on the agent.
  if (Array.isArray(plugin.capabilities) && !plugin.capabilities.includes('network')) {
    return 'Windows agents cannot limit the network, and this plugin does not declare the network capability.'
  }
  return ''
}

/**
 * What can be said about one target before pushing. `options.canAdministerSystem`: the caller is a system
 * administrator, the only one the backend queues a push for on a client PC without an organisation.
 */
export function assessPushTarget(
  plugin: Pick<PluginManifest, 'pluginId' | 'confinement' | 'capabilities' | 'runtimeType'>,
  target: PushTarget,
  options: { canAdministerSystem?: boolean } = {}
): PushTargetAssessment {
  const assessment = assessConfinement(plugin, target)
  const blockedReason = !mayControlClientPc(target.organizationId, options.canAdministerSystem === true)
    ? ORGANIZATIONLESS_CONTROL_HINT
    : (target.machineIdentifier ? '' : NO_MACHINE_IDENTIFIER)
  return { ...assessment, canReceive: !blockedReason, blockedReason }
}

function assessConfinement(plugin: Pick<PluginManifest, 'pluginId' | 'confinement' | 'capabilities' | 'runtimeType'>, target: PushTarget): Omit<PushTargetAssessment, 'blockedReason'> {
  const plugins = reportedPlugins(target.inventoryItems)
  const reported = plugins.find(p => p.pluginId === plugin.pluginId) ?? null
  const canReceive = !!target.machineIdentifier
  // A Lua plugin runs inside the agent: its OS confinement level is not applied, so it is never a reason to refuse.
  if (isLuaPlugin(plugin)) {
    return { reported, canReceive, outlook: 'sandbox', reason: 'A Lua plugin runs inside the agent in its Lua sandbox: no OS confinement applies, so the agent does not refuse it for its confinement level.' }
  }
  const allowsUnconfined = plugins.some(p => p.confinement?.unconfinedByPolicy === true)
  const refusedBefore = plugins.find(p => !!p.confinement?.refusal)
  const predicted = predictedRefusal(plugin, hostFamily(target.osVersion))

  if (predicted || refusedBefore) {
    const reason = predicted || `This agent reported that it could not confine ${refusedBefore!.name}: ${refusedBefore!.confinement!.refusal}`
    return allowsUnconfined
      ? { reported, canReceive, outlook: 'unconfined', reason: `${reason} This agent allows unconfined plugins, so it will run without that confinement.` }
      : { reported, canReceive, outlook: 'refuses', reason: `${reason} The agent refuses the plugin unless AllowUnconfinedPlugins is set there.` }
  }
  if (plugins.some(p => p.confinement?.applied === true && !p.confinement.unconfinedByPolicy)) {
    return { reported, canReceive, outlook: 'confines', reason: 'The agent reports a confinement it applied to another plugin.' }
  }
  return { reported, canReceive, outlook: 'unknown', reason: 'The agent has not reported a confined plugin yet. A Linux agent that does not run as root on a systemd host refuses process plugins.' }
}

// ───────────────────────────────────────────────────────────────── results

/** A row of `GET /api/v1/AgentCommand/{clientPcId}` (payloads never leave the backend). */
export interface AgentCommandRow {
  id: string
  type: string
  status: 'queued' | 'delivered' | 'completed' | 'failed' | string
  createdAt: string
  /** Who queued it (the pushing user's name); null on commands of a backend that did not record it. */
  createdBy?: string | null
  deliveredAt?: string | null
  result?: string | null
  /** What the command does, e.g. "Install plugin spindle-vibration-monitor 1.2.0". */
  summary?: string
}

/** The answer of `POST /api/v1/plugin/{id}/push/agent/{clientPcId}`. */
export interface PluginPushResponse {
  message?: string
  /** Id of the queued INSTALL_PLUGIN command; absent from a backend older than the field. */
  commandId?: string | null
}

/** The command id of a push answer, or null when the backend sent none. */
export function pushedCommandId(response: unknown): string | null {
  const id = (response as PluginPushResponse | null | undefined)?.commandId
  return typeof id === 'string' && id.trim() ? id.trim() : null
}

/** Clock difference tolerated between the browser and the server when matching a command to a push. */
const PUSH_MATCH_SKEW_MS = 30_000

/**
 * The install command this push queued.
 *
 * With the `commandId` the push answered: that command and no other; null while the list does not
 * (or no longer) hold it. Without one (a backend older than the field): the oldest INSTALL_PLUGIN
 * command created since the push began, which can be another plugin's when two pushes to the same
 * client PC overlap; the dialog says when it had to match this way.
 */
export function commandOfPush(commands: readonly AgentCommandRow[] | null | undefined, pushedAtMs: number, commandId?: string | null): AgentCommandRow | null {
  if (commandId) {
    const wanted = commandId.toLowerCase()
    return (commands ?? []).find(c => String(c.id).toLowerCase() === wanted) ?? null
  }
  const candidates = (commands ?? [])
    .filter(c => c.type === 'INSTALL_PLUGIN' && Date.parse(c.createdAt) >= pushedAtMs - PUSH_MATCH_SKEW_MS)
    .sort((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))
  return candidates[0] ?? null
}

/**
 * `sending` while the request runs; `not-queued` when the server refused (the reason is kept);
 * `queued` / `delivered` from the command list, then the outcome the agent reported: `completed` (it ran
 * the install command) or `failed` (its reason is the row's `result`). `expired` is only a command the
 * agent never fetched (`failed` with `result: "expired"`), not a failure the agent reported.
 */
export type PushDelivery = 'sending' | 'not-queued' | 'queued' | 'delivered' | 'completed' | 'failed' | 'expired'

/** The command list's `result` of a command that expired before the agent fetched it. */
export const EXPIRED_COMMAND_RESULT = 'expired'

export function deliveryOf(command: AgentCommandRow | null): PushDelivery {
  if (!command) return 'queued'
  switch (command.status) {
    case 'failed': return command.result === EXPIRED_COMMAND_RESULT ? 'expired' : 'failed'
    case 'completed': return 'completed'
    case 'delivered': return 'delivered'
    default: return 'queued'
  }
}

/** What the agent said when it reported the outcome (its reason for a failure); empty when it said nothing. */
export function agentOutcomeMessage(command: AgentCommandRow | null): string {
  const delivery = deliveryOf(command)
  if (delivery !== 'completed' && delivery !== 'failed') return ''
  return typeof command?.result === 'string' ? command.result.trim() : ''
}

const asSentence = (text: string): string => /[.!?]$/.test(text) ? text : `${text}.`

/** The sentence a result row adds about the agent's outcome: its reason for a failure, its message for a run. */
export function agentOutcomeDetail(command: AgentCommandRow | null): string {
  const message = agentOutcomeMessage(command)
  switch (deliveryOf(command)) {
    case 'failed': return message ? `The agent's reason: ${asSentence(message)}` : 'The agent gave no reason.'
    case 'completed': return message ? `The agent said: ${asSentence(message)}` : ''
    default: return ''
  }
}

export const PUSH_DELIVERY_INFO: Record<PushDelivery, { label: string; tone: StatusTone; meaning: string }> = {
  sending: { label: 'Sending…', tone: 'neutral', meaning: '' },
  'not-queued': { label: 'Not queued', tone: 'bad', meaning: 'The server did not queue the command.' },
  queued: { label: 'Queued', tone: 'info', meaning: 'Waiting for the agent\'s next report.' },
  delivered: { label: 'Delivered', tone: 'info', meaning: 'Handed to the agent, which has not reported the outcome yet (an older agent never does): this does not say it is installed.' },
  completed: { label: 'Run by the agent', tone: 'ok', meaning: 'The agent reported that it ran the install command.' },
  failed: { label: 'Failed', tone: 'bad', meaning: 'The agent reported that the install command failed.' },
  expired: { label: 'Expired', tone: 'bad', meaning: 'The agent did not fetch the command before it expired.' }
}

/**
 * What the agent's own report says about the pushed version, or null when it says nothing yet.
 * "Installed" is only ever claimed here, from the `plugin:<id>` component the agent reported.
 */
export function agentConfirmation(
  plugin: Pick<PluginManifest, 'version'>,
  reportedBefore: ReportedPlugin | null,
  reportedNow: ReportedPlugin | null
): { label: string; tone: StatusTone; detail: string } | null {
  if (!reportedNow) return null
  const refusal = reportedNow.confinement?.refusal
  const sameVersion = !!plugin.version && reportedNow.version === plugin.version
  if (sameVersion && reportedBefore?.version === plugin.version) {
    return { label: `Agent already reported ${reportedNow.version}`, tone: 'neutral', detail: refusal ? `Refused: ${refusal}` : 'The agent reported this version before the push; its report has not changed.' }
  }
  if (sameVersion) {
    return refusal
      ? { label: 'Agent refused it', tone: 'bad', detail: refusal }
      : { label: `Agent reports ${reportedNow.version} installed`, tone: 'ok', detail: `State: ${reportedNow.state}` }
  }
  return { label: `Agent reports ${reportedNow.version || 'another version'}`, tone: 'neutral', detail: 'Not the pushed version (yet).' }
}
