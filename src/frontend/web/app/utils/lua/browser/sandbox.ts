import type { BrowserLuaLimits, BrowserLuaRuntime } from './runtime'

/**
 * Client-side sandbox for UI extension scripts. A script gets a small, read-only, allow-listed API and nothing else:
 *
 * - `ctx`: a copy of the page context: `ctx.route` (path, name, params, query), `ctx.zone`, `ctx.station` and
 *   `ctx.ticket` (allow-listed fields of the station / ticket in view, when there is one), `ctx.now` (ISO time).
 * - `ui.toast(message, level?)` and `ui.badge(label, color?)`: collected as effects the host applies after the
 *   run (at most {@link CLIENT_LUA_LIMITS.maxToasts} / {@link CLIENT_LUA_LIMITS.maxBadges}).
 * - `fmt.number(n, decimals?)`, `fmt.percent(n, decimals?)`, `fmt.duration(seconds)`, `fmt.datetime(iso)`,
 *   `fmt.relative(iso)`: formatting helpers.
 * - `print(...)`: captured output lines.
 *
 * No network, no DOM, no storage: the Lua state has only string/table/math/utf8 and a reduced base library, and
 * JS values are copied in as plain tables. Runs are bounded in time and memory. Writes go to the server: a script
 * that must change plant data is a server-side UiExtension handler (invoked through the backend).
 */

export const CLIENT_LUA_LIMITS = {
  timeoutMs: 250,
  memoryBytes: 4 * 1024 * 1024,
  maxToasts: 3,
  maxBadges: 8,
  maxOutputLines: 100,
  maxTextLength: 300
} as const

export type ClientLuaToastLevel = 'info' | 'success' | 'warning' | 'error'
export const BADGE_COLORS = ['gray', 'blue', 'green', 'amber', 'red', 'indigo', 'purple'] as const
export type ClientLuaBadgeColor = (typeof BADGE_COLORS)[number]

export interface ClientLuaEffects {
  toasts: Array<{ message: string; level: ClientLuaToastLevel }>
  badges: Array<{ label: string; color: ClientLuaBadgeColor }>
}

export interface ClientLuaRunResult {
  success: boolean
  returnValue?: unknown
  output: string[]
  error?: string
  effects: ClientLuaEffects
  durationMs: number
}

/** Page context a host passes; only the allow-listed parts reach the script. */
export interface ClientLuaContextInput {
  route?: { path?: string; name?: unknown; params?: Record<string, unknown>; query?: Record<string, unknown> } | null
  zone?: string | null
  station?: Record<string, unknown> | null
  ticket?: Record<string, unknown> | null
}

/** Fields of a station a client script may read. */
export const STATION_FIELDS = [
  'id', 'name', 'displayName', 'customIdentifier', 'machineType', 'status', 'operationalState', 'criticality', 'location', 'lineName'
] as const

/** Fields of a ticket a client script may read. */
export const TICKET_FIELDS = [
  'id', 'ticketNumber', 'title', 'status', 'priority', 'machineId', 'stationName', 'assignedTo', 'isEscalated', 'createdAt', 'dueAt', 'slaDeadline'
] as const

const clip = (value: string, max: number = CLIENT_LUA_LIMITS.maxTextLength) => (value.length > max ? `${value.slice(0, max - 1)}…` : value)

function primitive(value: unknown): string | number | boolean | undefined {
  if (typeof value === 'string') return clip(value, 1000)
  if (typeof value === 'number') return Number.isFinite(value) ? value : undefined
  if (typeof value === 'boolean') return value
  if (value instanceof Date) return value.toISOString()
  return undefined
}

function pick(source: Record<string, unknown> | null | undefined, fields: readonly string[]): Record<string, string | number | boolean> | undefined {
  if (!source || typeof source !== 'object') return undefined
  const out: Record<string, string | number | boolean> = {}
  for (const field of fields) {
    const value = primitive(source[field])
    if (value !== undefined) out[field] = value
  }
  return out
}

function flatRecord(source: Record<string, unknown> | null | undefined, maxKeys = 32): Record<string, string> {
  const out: Record<string, string> = {}
  if (!source || typeof source !== 'object') return out
  for (const [key, value] of Object.entries(source).slice(0, maxKeys)) {
    const flat = Array.isArray(value) ? value[0] : value
    const v = primitive(flat)
    if (v !== undefined) out[clip(key, 64)] = String(v)
  }
  return out
}

/** The `ctx` table a script sees: allow-listed, primitive-only, size-bounded. */
export function sanitizeContext(input: ClientLuaContextInput, now: Date = new Date()): Record<string, unknown> {
  const ctx: Record<string, unknown> = {
    route: {
      path: clip(String(input.route?.path ?? ''), 500),
      name: typeof input.route?.name === 'string' ? clip(input.route.name, 200) : '',
      params: flatRecord(input.route?.params),
      query: flatRecord(input.route?.query)
    },
    zone: typeof input.zone === 'string' ? input.zone : '',
    now: now.toISOString()
  }
  const station = pick(input.station, STATION_FIELDS)
  if (station) ctx.station = station
  const ticket = pick(input.ticket, TICKET_FIELDS)
  if (ticket) ctx.ticket = ticket
  return ctx
}

const toText = (value: unknown): string => {
  if (value === undefined || value === null) return 'nil'
  if (typeof value === 'object') return '<table>'
  return String(value)
}

function toNumber(value: unknown): number | null {
  const n = typeof value === 'number' ? value : typeof value === 'string' ? Number(value) : NaN
  return Number.isFinite(n) ? n : null
}

function decimalsOf(value: unknown, fallback: number): number {
  const n = toNumber(value)
  return n === null ? fallback : Math.min(6, Math.max(0, Math.round(n)))
}

/** Formatting helpers (`fmt.*`): pure functions of their arguments. */
export function createFormatters(now: () => Date = () => new Date()) {
  return {
    number: (value: unknown, decimals?: unknown) => {
      const n = toNumber(value)
      if (n === null) return ''
      const d = decimalsOf(decimals, 0)
      return n.toLocaleString('en-US', { minimumFractionDigits: d, maximumFractionDigits: d })
    },
    percent: (value: unknown, decimals?: unknown) => {
      const n = toNumber(value)
      return n === null ? '' : `${n.toFixed(decimalsOf(decimals, 1))}%`
    },
    duration: (seconds: unknown) => {
      const n = toNumber(seconds)
      if (n === null) return ''
      let rest = Math.max(0, Math.round(n))
      const d = Math.floor(rest / 86400); rest -= d * 86400
      const h = Math.floor(rest / 3600); rest -= h * 3600
      const m = Math.floor(rest / 60); const s = rest - m * 60
      const parts = [d ? `${d}d` : '', h ? `${h}h` : '', m ? `${m}m` : '', s || (!d && !h && !m) ? `${s}s` : '']
      return parts.filter(Boolean).slice(0, 2).join(' ')
    },
    datetime: (iso: unknown) => {
      if (typeof iso !== 'string') return ''
      const date = new Date(iso)
      return Number.isNaN(date.getTime()) ? '' : date.toISOString().replace('T', ' ').slice(0, 16)
    },
    relative: (iso: unknown) => {
      if (typeof iso !== 'string') return ''
      const date = new Date(iso)
      if (Number.isNaN(date.getTime())) return ''
      const diff = Math.round((date.getTime() - now().getTime()) / 1000)
      const abs = Math.abs(diff)
      const [size, unit] = abs < 60 ? [1, 'second'] : abs < 3600 ? [60, 'minute'] : abs < 86400 ? [3600, 'hour'] : [86400, 'day']
      const n = Math.round(abs / size)
      const text = `${n} ${unit}${n === 1 ? '' : 's'}`
      return diff >= 0 ? `in ${text}` : `${text} ago`
    }
  }
}

/** Runs a UI extension script in the browser sandbox. Never throws: failures come back as `success: false`. */
export async function runClientLua(
  runtime: BrowserLuaRuntime,
  code: string,
  context: ClientLuaContextInput,
  limits: Partial<BrowserLuaLimits> = {}
): Promise<ClientLuaRunResult> {
  const started = Date.now()
  const effects: ClientLuaEffects = { toasts: [], badges: [] }
  const output: string[] = []

  const ui = {
    toast: (message: unknown, level?: unknown) => {
      if (effects.toasts.length >= CLIENT_LUA_LIMITS.maxToasts) return false
      const lvl: ClientLuaToastLevel = level === 'success' || level === 'warning' || level === 'error' ? level : 'info'
      effects.toasts.push({ message: clip(toText(message)), level: lvl })
      return true
    },
    badge: (label: unknown, color?: unknown) => {
      if (effects.badges.length >= CLIENT_LUA_LIMITS.maxBadges) return false
      const c = (BADGE_COLORS as readonly string[]).includes(String(color)) ? (color as ClientLuaBadgeColor) : 'blue'
      effects.badges.push({ label: clip(toText(label), 60), color: c })
      return true
    }
  }
  const print = (...args: unknown[]) => {
    if (output.length < CLIENT_LUA_LIMITS.maxOutputLines) output.push(clip(args.map(toText).join('\t'), 1000))
    else if (output.length === CLIENT_LUA_LIMITS.maxOutputLines) output.push('[output truncated]')
  }

  try {
    const returnValue = await runtime.run(code, { ctx: sanitizeContext(context), ui, fmt: createFormatters(), print }, {
      timeoutMs: limits.timeoutMs ?? CLIENT_LUA_LIMITS.timeoutMs,
      memoryBytes: limits.memoryBytes ?? CLIENT_LUA_LIMITS.memoryBytes
    }, 'extension')
    return { success: true, returnValue, output, effects, durationMs: Date.now() - started }
  } catch (caught) {
    return {
      success: false,
      error: caught instanceof Error ? caught.message : String(caught),
      output,
      effects,
      durationMs: Date.now() - started
    }
  }
}

/** The `client_script` of a UI extension (`props = { client_script = [[ ... ]] }`), when it has one. */
export function clientScriptOf(extension: { properties?: Record<string, unknown> | null }): string | null {
  const script = extension.properties?.client_script ?? extension.properties?.clientScript
  return typeof script === 'string' && script.trim() ? script : null
}
