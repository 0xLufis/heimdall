/**
 * Controlling a plugin on one client PC (`POST /api/clients/{id}/plugin-control`, which queues the signed
 * `PLUGIN_CONTROL` command through `POST /api/v1/AgentCommand/{clientPcId}/plugin-control`, EndpointConfigManagement).
 *
 * Operations (docs/architecture/AGENT_PLUGINS.md section 5): `start` / `stop` / `restart` (service plugins),
 * `rollback` (swaps to the kept previous version), `configure` (`enabled` and / or `configuration`; values merge into
 * the agent's settings, `null` removes one), `action` (a named plugin action). The backend answers "queued"; the
 * command list (`GET /api/clients/{id}/commands`) then says delivered and the outcome the agent reported, as for a
 * plugin push (`pluginPush.ts`).
 *
 * Secret values: the configure form never shows or pre-fills a value (the agent returns secrets as `***` and the
 * server keeps no copy of the effective configuration); a secret left empty is not sent, so it stays as it is.
 */
import type { StatusTone } from '~/components/common/StatusBadge.vue'
import type { ReportedPlugin } from '~/utils/agentPlugins'
import type { AgentCommandRow, PushDelivery } from '~/utils/pluginPush'

export { PLUGIN_CONTROL_OPERATIONS, canonicalPluginId, validatePluginControlBody, type PluginControlBody, type PluginControlOperation } from '~/utils/pluginControlRequest'
import { isPlainObject, type PluginControlOperation } from '~/utils/pluginControlRequest'

/** The controls a reported plugin offers: start / stop / restart for service plugins, rollback with a kept version. */
export function pluginControlsFor(plugin: Pick<ReportedPlugin, 'kind' | 'previousVersion'>): { lifecycle: boolean; rollback: boolean; configure: boolean } {
  return {
    lifecycle: String(plugin.kind ?? '').toLowerCase() === 'service',
    rollback: typeof plugin.previousVersion === 'string' && plugin.previousVersion.trim() !== '',
    configure: true
  }
}

export const PLUGIN_OPERATION_LABELS: Record<PluginControlOperation, string> = {
  start: 'Start',
  stop: 'Stop',
  restart: 'Restart',
  rollback: 'Roll back',
  configure: 'Configure',
  action: 'Run action'
}

/** The command list's summary of a `PLUGIN_CONTROL` command (backend `AgentCommandSummaries`). */
export function pluginControlSummary(pluginId: string, operation: PluginControlOperation, actionName?: string): string {
  return operation === 'action' && actionName ? `Plugin ${pluginId}: action ${actionName}` : `Plugin ${pluginId}: ${operation}`
}

/** Clock difference tolerated between the browser and the server when matching a command to a request. */
const MATCH_SKEW_MS = 30_000

/**
 * The `PLUGIN_CONTROL` command a request queued: the backend answers no command id for it, so the oldest one with the
 * same summary (plugin and operation) created since the request began. Two identical requests to the same PC in the
 * same moment can swap; the dialog says the match is by time.
 */
export function commandOfControl(
  commands: readonly AgentCommandRow[] | null | undefined,
  sentAtMs: number,
  pluginId: string,
  operation: PluginControlOperation,
  actionName?: string
): AgentCommandRow | null {
  const summary = pluginControlSummary(pluginId, operation, actionName)
  const candidates = (commands ?? [])
    .filter(c => c.type === 'PLUGIN_CONTROL' && Date.parse(c.createdAt) >= sentAtMs - MATCH_SKEW_MS && (!c.summary || c.summary === summary))
    .sort((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))
  return candidates[0] ?? null
}

/** The words for a control command's state (the push's states, about a control command instead of an install). */
export const CONTROL_DELIVERY_INFO: Record<PushDelivery, { label: string; tone: StatusTone; meaning: string }> = {
  sending: { label: 'Sending…', tone: 'neutral', meaning: '' },
  'not-queued': { label: 'Not queued', tone: 'bad', meaning: 'The server did not queue the command.' },
  queued: { label: 'Queued', tone: 'info', meaning: 'Waiting for the agent\'s next report.' },
  delivered: { label: 'Delivered', tone: 'info', meaning: 'Handed to the agent, which has not reported the outcome yet (an older agent never does).' },
  completed: { label: 'Done by the agent', tone: 'ok', meaning: 'The agent reported that it carried out the command.' },
  failed: { label: 'Failed', tone: 'bad', meaning: 'The agent reported that the command failed.' },
  expired: { label: 'Expired', tone: 'bad', meaning: 'The agent did not fetch the command before it expired.' }
}

// ───────────────────────────────────────────────────────────────── configure form

/** `PluginConfigurationSchema` of a manifest (camelCase as the API returns it). */
export interface PluginConfigurationSchema {
  properties?: Record<string, PluginConfigurationProperty> | null
  required?: string[] | null
}
export interface PluginConfigurationProperty {
  /** `string` | `integer` | `number` | `boolean` | `array` (of strings). */
  type?: string
  description?: string | null
  default?: unknown
  enum?: string[] | null
  minimum?: number | null
  maximum?: number | null
  secret?: boolean
}

export interface ConfigurationField {
  name: string
  type: 'string' | 'integer' | 'number' | 'boolean' | 'array'
  description: string
  required: boolean
  secret: boolean
  options: string[]
  minimum: number | null
  maximum: number | null
  /** The schema default as text, for the placeholder (never for a secret). */
  defaultText: string
}

/** Same names the agent treats as secret without a schema flag (`PluginManifestRules.LooksSecret`). */
export function looksSecret(name: string): boolean {
  const n = name.replace(/[_-]/g, '').toLowerCase()
  return ['token', 'secret', 'password', 'apikey', 'privatekey', 'credential'].some(f => n.includes(f))
}

const FIELD_TYPES = new Set(['string', 'integer', 'number', 'boolean', 'array'])

/** The form fields of a schema, in name order; null when there is no schema to build a form from. */
export function schemaFields(schema: PluginConfigurationSchema | null | undefined): ConfigurationField[] | null {
  const properties = schema?.properties
  if (!properties || typeof properties !== 'object' || !Object.keys(properties).length) return null
  const required = new Set((schema?.required ?? []).map(r => r.toLowerCase()))
  return Object.entries(properties)
    .map(([name, p]) => {
      const type = String(p?.type ?? 'string').toLowerCase()
      const secret = p?.secret === true || looksSecret(name)
      const def = p?.default
      return {
        name,
        type: (FIELD_TYPES.has(type) ? type : 'string') as ConfigurationField['type'],
        description: typeof p?.description === 'string' ? p.description : '',
        required: required.has(name.toLowerCase()),
        secret,
        options: Array.isArray(p?.enum) ? p!.enum!.map(String) : [],
        minimum: typeof p?.minimum === 'number' ? p.minimum : null,
        maximum: typeof p?.maximum === 'number' ? p.maximum : null,
        defaultText: secret || def === undefined || def === null ? '' : Array.isArray(def) ? def.map(String).join(', ') : String(def)
      }
    })
    .sort((a, b) => a.name.localeCompare(b.name))
}

/**
 * Form values: text for strings, numbers and arrays (comma separated); `'true'` / `'false'` / `''` for booleans.
 * An empty value means "leave as it is" (not sent); `clear` lists the names to remove (sent as `null`, the default applies).
 */
export function configurationFromForm(
  fields: readonly ConfigurationField[],
  values: Readonly<Record<string, string | number>>,
  clear: ReadonlySet<string> = new Set()
): { configuration: Record<string, unknown>; problems: string[] } {
  const configuration: Record<string, unknown> = {}
  const problems: string[] = []
  for (const field of fields) {
    if (clear.has(field.name)) { configuration[field.name] = null; continue }
    const raw = String(values[field.name] ?? '').trim()
    if (raw === '') continue
    switch (field.type) {
      case 'boolean':
        if (raw !== 'true' && raw !== 'false') { problems.push(`${field.name}: choose yes or no.`); continue }
        configuration[field.name] = raw === 'true'
        break
      case 'integer':
      case 'number': {
        const n = Number(raw)
        if (!Number.isFinite(n) || (field.type === 'integer' && !Number.isInteger(n))) { problems.push(`${field.name}: ${field.type === 'integer' ? 'a whole number' : 'a number'} is needed.`); continue }
        if (field.minimum !== null && n < field.minimum) { problems.push(`${field.name}: at least ${field.minimum}.`); continue }
        if (field.maximum !== null && n > field.maximum) { problems.push(`${field.name}: at most ${field.maximum}.`); continue }
        configuration[field.name] = n
        break
      }
      case 'array':
        configuration[field.name] = raw.split(',').map(s => s.trim()).filter(Boolean)
        break
      default:
        if (field.options.length && !field.options.some(o => o.toLowerCase() === raw.toLowerCase())) { problems.push(`${field.name}: one of ${field.options.join(', ')}.`); continue }
        configuration[field.name] = raw
    }
  }
  return { configuration, problems }
}

/** The JSON editor's text as a configuration object, or the reason it is not one. Empty text is "no change". */
export function parseConfigurationJson(text: string): { configuration: Record<string, unknown> } | { error: string } {
  const trimmed = text.trim()
  if (!trimmed) return { configuration: {} }
  let parsed: unknown
  try {
    parsed = JSON.parse(trimmed)
  } catch (e) {
    return { error: `Not valid JSON: ${(e as Error).message}` }
  }
  if (!isPlainObject(parsed)) return { error: 'The configuration must be a JSON object, e.g. { "sampleRateHz": 2000 }.' }
  return { configuration: parsed }
}

/** The names among a configuration that are secret by name or by the schema (shown as "a secret value" in summaries). */
export function secretNames(configuration: Record<string, unknown>, fields: readonly ConfigurationField[] | null): string[] {
  return Object.keys(configuration).filter(k => looksSecret(k) || !!fields?.some(f => f.secret && f.name.toLowerCase() === k.toLowerCase()))
}
