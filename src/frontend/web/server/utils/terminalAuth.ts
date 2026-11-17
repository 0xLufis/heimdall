import type { H3Event } from 'h3'
import { createError, getHeader } from 'h3'
import { timingSafeEqual } from 'node:crypto'
import { resolveSessionUser } from './authHelper'
import { isExplicitDevMode, isTerminalAuthBypassEnabled } from './devMode'
import { resolveBoundStationsByClientPc, resolveWorkstationCertificate } from './terminalCertAuth'


/**
 * Authentication for shop-floor kiosk terminals (`/api/terminal/*`).
 *
 * A request is accepted when ONE of the following holds:
 *  1. It presents a workstation token listed in `HEIMDALL_TERMINAL_TOKENS` — the documented fallback.
 *     Each entry binds a token (min. 16 characters, compared in constant time) to the workstation's
 *     ClientPc: `<token>@<clientPcId>` takes the stations bound to that ClientPc in the backend
 *     (StationControllers, via `workstation-identity { clientPcId }`); the older
 *     `<token>@<clientPcId>:<stationKey>|<stationKey>` (station GUIDs or custom identifiers) pins
 *     them in the entry instead. Entries without a ClientPc are ignored (logged once): an unbound
 *     token would open every station and its organisation's tickets.
 *  2. It carries a valid session (Better-Auth, or a development SSO simulation session; the same
 *     resolution `getAuthenticatedUser` uses).
 *  3. Production path: the workstation's computer certificate, forwarded by a TLS-terminating
 *     reverse proxy (`HEIMDALL_TRUST_CLIENT_CERT_HEADER=true` + `HEIMDALL_TRUSTED_PROXIES`),
 *     validated by the backend PKI and mapped to a ClientPc. Only the stations bound to that
 *     controller are allowed (`assertTerminalStationAccess`), others get 403. Token kiosks are
 *     station-bound the same way.
 *  4. Explicit dev mode (`HEIMDALL_ENABLE_DEV=true`) or Vitest: the documented demo tokens
 *     `kiosk-token-op10` / `test-token`.
 *  5. Dev / demo bypass: `HEIMDALL_ENABLE_DEV=true` and `NODE_ENV` is not `production` — no
 *     credentials at all (logged once at startup by server/dev/plugins/terminalAuthNotice.ts).
 */

export type TerminalAuthMethod = 'session' | 'workstation-token' | 'client-certificate' | 'dev-token' | 'dev-bypass'

export interface TerminalAuthResult {
  method: TerminalAuthMethod
  principal: string
  /** Certificate and workstation-token auth: the workstation's ClientPc. */
  clientPcId?: string
  /** Certificate and workstation-token auth: station GUIDs / custom identifiers (lower case) this workstation may open. */
  allowedStations?: string[]
  /** Certificate auth only: the verified certificate (PEM), re-validated by the backend on ticket creation. */
  certificatePem?: string
}

/** One `HEIMDALL_TERMINAL_TOKENS` entry: a workstation token bound to its ClientPc and stations. */
export interface TerminalTokenBinding {
  token: string
  clientPcId: string
  /** Lower case; empty when the backend's bindings of `clientPcId` apply (`<token>@<clientPcId>`). */
  stations: string[]
}

/** Methods whose kiosk is a workstation bound to its stations (not a user, not dev). */
export const STATION_BOUND_METHODS: ReadonlySet<TerminalAuthMethod> = new Set(['client-certificate', 'workstation-token'])

const DEV_TOKENS = ['kiosk-token-op10', 'test-token']

function safeEqual(a: string, b: string): boolean {
  const ab = Buffer.from(a)
  const bb = Buffer.from(b)
  return ab.length === bb.length && timingSafeEqual(ab, bb)
}

const warnedEntries = new Set<string>()
const GUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

/**
 * Parses one `<token>@<clientPcId>` or `<token>@<clientPcId>:<stationKey>|<stationKey>` entry; null
 * (and a one-time warning naming only the token prefix) when the token is short, the ClientPc is
 * missing, or a `:` is followed by no station.
 */
export function parseTerminalTokenEntry(entry: string): TerminalTokenBinding | null {
  const at = entry.indexOf('@')
  const token = (at < 0 ? entry : entry.slice(0, at)).trim()
  const binding = at < 0 ? '' : entry.slice(at + 1)
  const colon = binding.indexOf(':')
  const clientPcId = (colon < 0 ? binding : binding.slice(0, colon)).trim()
  const stations = (colon < 0 ? '' : binding.slice(colon + 1)).split('|').map(s => s.trim().toLowerCase()).filter(Boolean)
  const key = token.slice(0, 4)
  if (token.length >= 16 && clientPcId && (colon < 0 || stations.length > 0)) {
    // The backend identifies the workstation by its ClientPc id, a GUID: anything else (a host name, say)
    // is refused there on every call. Kept (the kiosk then reports a server configuration error), named once.
    if (!GUID_RE.test(clientPcId) && !warnedEntries.has(`guid:${key}`)) {
      warnedEntries.add(`guid:${key}`)
      console.warn(`[terminal-auth] HEIMDALL_TERMINAL_TOKENS entry ${key}…: the ClientPc "${clientPcId}" is not a GUID; the backend refuses it (use the client PC's id from Heimdall)`)
    }
    return { token, clientPcId, stations }
  }

  if (!warnedEntries.has(key)) {
    warnedEntries.add(key)
    console.warn(`[terminal-auth] ignoring HEIMDALL_TERMINAL_TOKENS entry ${key}…: expected <token, min. 16 chars>@<clientPcId>[:<stationKey>|<stationKey>]`)
  }
  return null
}

export function configuredTerminalTokens(): TerminalTokenBinding[] {
  return (process.env.HEIMDALL_TERMINAL_TOKENS || '')
    .split(',')
    .map(t => t.trim())
    .filter(Boolean)
    .map(parseTerminalTokenEntry)
    .filter((b): b is TerminalTokenBinding => b !== null)
}

export function matchTerminalToken(token: string | undefined | null): TerminalAuthResult | null {
  if (!token) return null
  const candidate = token.trim()
  const binding = configuredTerminalTokens().find(b => safeEqual(b.token, candidate))
  if (binding) {
    return {
      method: 'workstation-token',
      principal: `workstation:${candidate.slice(0, 4)}…`,
      clientPcId: binding.clientPcId,
      allowedStations: binding.stations
    }
  }
  if (__HEIMDALL_DEV__ && isExplicitDevMode() && process.env.NODE_ENV !== 'production' && DEV_TOKENS.some(t => safeEqual(t, candidate))) {
    return { method: 'dev-token', principal: `dev:${candidate}` }
  }
  return null
}

let warnedQueryToken = false

/**
 * A workstation token in the query string (`?token=`): only explicit dev mode reads it. Elsewhere it is
 * ignored, with one warning: request lines end up in reverse-proxy and load-balancer access logs, where a
 * long-lived token could be read and replayed. The kiosk page sends `X-Terminal-Token`.
 */
function queryTokenOf(event: H3Event): string | undefined {
  const token = new URL(event.path || '/', 'http://local').searchParams.get('token') || undefined
  if (!token) return undefined
  if (__HEIMDALL_DEV__ && isExplicitDevMode()) return token
  if (!warnedQueryToken) {
    warnedQueryToken = true
    console.warn('[terminal-auth] ignoring a workstation token in the query string of /api/terminal/*: send it in the X-Terminal-Token header (reload kiosk pages opened before this version)')
  }
  return undefined
}

/**
 * The terminal credentials a request carries, without the dev bypass; null when it carries none. The
 * token comes from `X-Terminal-Token` (what the kiosk page sends), `X-Workstation-Token` or
 * `Authorization: Bearer`, `bodyToken` (POST handlers that read a JSON body), and `?token=` only in
 * explicit dev mode; then a session, then the workstation certificate. A POST handler calls this before
 * reading its body, so a request without credentials in its headers costs no more than a capped read.
 */
export async function resolveTerminalCredentials(event: H3Event, bodyToken?: string): Promise<TerminalAuthResult | null> {
  const authHeader = getHeader(event, 'authorization')
  const bearer = authHeader?.startsWith('Bearer ') ? authHeader.substring(7) : undefined
  const queryToken = queryTokenOf(event)
  const headerToken = getHeader(event, 'x-terminal-token') || getHeader(event, 'x-workstation-token')

  for (const token of [headerToken, bearer, bodyToken, queryToken]) {
    const match = matchTerminalToken(token)
    if (!match) continue
    // `<token>@<clientPcId>` entries: the stations the backend binds to that ClientPc.
    if (match.method === 'workstation-token' && match.allowedStations?.length === 0 && match.clientPcId) {
      return { ...match, allowedStations: await resolveBoundStationsByClientPc(match.clientPcId, event) }
    }
    return match
  }

  // Sessions: any signed-in Better-Auth session (the development SSO simulation issues real ones).
  const user = await resolveSessionUser(event)
  if (user?.id) return { method: 'session', principal: `user:${user.id}` }

  return await resolveWorkstationCertificate(event)
}

/**
 * Resolves terminal credentials ({@link resolveTerminalCredentials}), then the dev bypass, or throws 401.
 * `bodyToken` lets POST handlers accept the token from the JSON body as well.
 */
export async function requireTerminalAuth(event: H3Event, bodyToken?: string): Promise<TerminalAuthResult> {
  const credentials = await resolveTerminalCredentials(event, bodyToken)
  if (credentials) return credentials

  if (__HEIMDALL_DEV__ && isTerminalAuthBypassEnabled()) {
    return { method: 'dev-bypass', principal: 'dev:unauthenticated-kiosk' }
  }

  throw createError({
    statusCode: 401,
    statusMessage: 'Workstation terminal authentication required. Provide a registered workstation token or client certificate.'
  })
}

/**
 * Station scoping for workstation kiosks (certificate or workstation token): 403 unless one of
 * `stationKeys` (requested id, station GUID, custom identifier) is bound to the workstation.
 * Sessions (the backend applies the operator's tenant) and dev methods are not station-scoped.
 */
export function assertTerminalStationAccess(auth: TerminalAuthResult, ...stationKeys: Array<string | null | undefined>) {
  if (!STATION_BOUND_METHODS.has(auth.method)) return
  const allowed = new Set(auth.allowedStations || [])
  if (stationKeys.some(k => k && allowed.has(String(k).toLowerCase()))) return
  throw createError({
    statusCode: 403,
    statusMessage: 'This workstation is not bound to the requested station.'
  })
}

/**
 * The first of `stationKeys` bound to a workstation kiosk, or undefined. A pinned token entry may list a
 * station by id or by custom identifier only, so a request naming both is allowed on either; the caller
 * then hands the backend the key that passed, never another key from the same request.
 */
export function boundTerminalStationKey(auth: TerminalAuthResult, ...stationKeys: Array<string | null | undefined>): string | undefined {
  const allowed = new Set(auth.allowedStations || [])
  return stationKeys.find((k): k is string => !!k && allowed.has(k.toLowerCase())) ?? undefined
}
