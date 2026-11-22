/**
 * The request of `POST /api/clients/{id}/plugin-control` (backend `PluginControlRequest`), validated the way the backend
 * does it. No imports: the BFF route and the page share it.
 */
export const PLUGIN_CONTROL_OPERATIONS = ['start', 'stop', 'restart', 'rollback', 'configure', 'action'] as const
export type PluginControlOperation = typeof PLUGIN_CONTROL_OPERATIONS[number]

/** The body of the BFF route (and of the backend endpoint). */
export interface PluginControlBody {
  pluginId: string
  operation: PluginControlOperation
  enabled?: boolean
  configuration?: Record<string, unknown>
  actionName?: string
  arguments?: Record<string, unknown>
}

/** Same rule as the backend's `PluginIds` (lower-case slug, 64 characters at most). */
const PLUGIN_ID = /^[a-z0-9](?:[a-z0-9._-]{0,62}[a-z0-9_-])?$/
const WINDOWS_DEVICE_NAMES = new Set(['con', 'prn', 'aux', 'nul', ...Array.from({ length: 10 }, (_, i) => `com${i}`), ...Array.from({ length: 10 }, (_, i) => `lpt${i}`)])

/** The canonical plugin id (trimmed, lower case), or null when it is not one. */
export function canonicalPluginId(value: unknown): string | null {
  if (typeof value !== 'string') return null
  const id = value.trim().toLowerCase()
  if (!PLUGIN_ID.test(id) || WINDOWS_DEVICE_NAMES.has(id.split('.')[0]!)) return null
  return id
}

export const isPlainObject = (value: unknown): value is Record<string, unknown> =>
  !!value && typeof value === 'object' && !Array.isArray(value) && Object.getPrototypeOf(value) === Object.prototype

/** Longest action name the route passes on (names are short words such as `reload`). */
export const MAX_ACTION_NAME_LENGTH = 100

/**
 * The request body for the backend, built only from the documented fields, or the reason it is refused. Fields an
 * operation does not use are dropped (a `start` never carries a configuration).
 */
export function validatePluginControlBody(input: unknown): { body: PluginControlBody } | { error: string } {
  if (!isPlainObject(input)) return { error: 'A JSON object with pluginId and operation is required.' }
  const pluginId = canonicalPluginId(input.pluginId)
  if (!pluginId) return { error: 'pluginId is not a plugin id: lower-case letters, digits, \'.\', \'_\' and \'-\'.' }
  const operation = typeof input.operation === 'string' ? input.operation.trim().toLowerCase() : ''
  if (!(PLUGIN_CONTROL_OPERATIONS as readonly string[]).includes(operation)) {
    return { error: `operation must be one of ${PLUGIN_CONTROL_OPERATIONS.join(', ')}.` }
  }
  const body: PluginControlBody = { pluginId, operation: operation as PluginControlOperation }
  if (operation === 'configure') {
    if (input.enabled !== undefined && input.enabled !== null) {
      if (typeof input.enabled !== 'boolean') return { error: 'enabled must be true or false.' }
      body.enabled = input.enabled
    }
    if (input.configuration !== undefined && input.configuration !== null) {
      if (!isPlainObject(input.configuration)) return { error: 'configuration must be a JSON object of settings.' }
      body.configuration = input.configuration
    }
    if (body.enabled === undefined && (!body.configuration || !Object.keys(body.configuration).length)) {
      return { error: 'configure needs enabled or at least one configuration value.' }
    }
  }
  if (operation === 'action') {
    const name = typeof input.actionName === 'string' ? input.actionName.trim() : ''
    if (!name) return { error: 'actionName is required for operation \'action\'.' }
    if (name.length > MAX_ACTION_NAME_LENGTH) return { error: `actionName is longer than ${MAX_ACTION_NAME_LENGTH} characters.` }
    body.actionName = name
    if (input.arguments !== undefined && input.arguments !== null) {
      if (!isPlainObject(input.arguments)) return { error: 'arguments must be a JSON object.' }
      body.arguments = input.arguments
    }
  }
  return { body }
}
