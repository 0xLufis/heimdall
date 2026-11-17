import { BlockList, isIP } from 'node:net'
import { networkInterfaces } from 'node:os'
import { lookup } from 'node:dns/promises'
import { auth } from './auth'
import { backendBaseUrl } from './backendBaseUrl'
import { roleSatisfies } from '../../shared/roles'
import { asFetchError } from '../../app/utils/fetchError'

/**
 * Remote-desktop gateway: an authenticated WebSocket relay in the BFF for noVNC, so controllers on
 * OT VLANs are reachable through the web UI's origin without exposing their VNC / websockify ports
 * to operator workstations (`server/api/remote-desktop/[controllerId].ts`).
 *
 * Not an open proxy: the browser names only a controller id. The BFF resolves that controller's
 * registered endpoint from the backend AS THE CALLER (`GET /api/v1/ClientPc/{id}/remote-access`:
 * 404 outside the caller's organisation) and relays to that endpoint only when the target policy
 * allows it ({@link resolveGatewayTarget}, fail closed): without `HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS`
 * only to the controller's own reported address, with it only into the listed networks / hosts, and
 * never to loopback, link-local or the BFF host's own addresses unless an entry names them exactly.
 * Opt-in per deployment (`HEIMDALL_REMOTE_DESKTOP_GATEWAY=true`), `RemoteExecution` required.
 */

export interface GatewayEndpoint {
  host: string | null
  port: number
  path: string
  secure: boolean
}

export interface GatewayAuthorization {
  userId: string
  userName: string
  controllerId: string
  /** The registered endpoint (logged). */
  targetUrl: string
  /** What the relay connects to: `targetUrl`, with a host name pinned to the address that was checked (ws://). */
  connectUrl: string
}

/** The controller's own address as the backend reports it (agent-reported IP address and host name). */
export interface ControllerAddress {
  ipAddress?: string | null
  hostname?: string | null
}

/** A refusal: HTTP status for the upgrade response and a message for the log / client. */
export class GatewayRefusal extends Error {
  constructor(public status: number, message: string) {
    super(message)
  }
}

const HOST_PATTERN = /^(\[[0-9A-Fa-f:.]{2,45}\]|[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?)$/
const PATH_PATTERN = /^[A-Za-z0-9._~\-/?=&%]{0,256}$/
const GUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

/** Concurrent relays per user and in total (a relay holds two sockets). */
export const MAX_SESSIONS_PER_USER = 4
export const MAX_SESSIONS_TOTAL = 64

/**
 * Byte limits of one relay (server/api/remote-desktop/[controllerId].ts). Mutable for tests only.
 * - `maxClientMessageBytes`: noVNC sends RFB in messages of at most 10 KiB (its send queue), so a
 *   larger message is not a viewer; also the WebSocket server's `maxPayload` (server/plugins/websocketRoutes.ts),
 *   which refuses it before it is buffered.
 * - `maxUpstreamMessageBytes`: one message from the controller (an uncompressed framebuffer update of a
 *   1080p screen is about 8 MB).
 * - `maxPendingBytes` / `maxPendingMessages`: what the viewer may send while the controller connection opens.
 * - `maxBufferedBytes`: bytes a socket may hold unsent; a side that does not read (or a stalled
 *   controller) closes the relay instead of growing the BFF's memory. RFB is client-pull, so a working
 *   viewer has at most about one framebuffer update in flight.
 */
export const relayLimits = {
  maxClientMessageBytes: 64 * 1024,
  maxUpstreamMessageBytes: 16 * 1024 * 1024,
  maxPendingBytes: 1024 * 1024,
  maxPendingMessages: 256,
  maxBufferedBytes: 32 * 1024 * 1024
}

/**
 * Timing of one relay. Mutable for tests only.
 * - `revalidateMs`: how often an open relay checks again that its session is valid, still holds
 *   `RemoteExecution`, still sees the controller and its endpoint is unchanged (closed with 1008 otherwise).
 * - `maxSessionMs`: overrides `HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES` (tests).
 */
export const relayTimings: { revalidateMs: number; maxSessionMs: number | undefined } = {
  revalidateMs: 60_000,
  maxSessionMs: undefined
}

const DEFAULT_MAX_SESSION_MINUTES = 480

/** Longest a relay stays open (`HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES`, default 8 hours). */
export function maxSessionMs(): number {
  if (relayTimings.maxSessionMs !== undefined) return relayTimings.maxSessionMs
  const minutes = Number(process.env.HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES)
  return (Number.isFinite(minutes) && minutes > 0 ? minutes : DEFAULT_MAX_SESSION_MINUTES) * 60_000
}

/** The request headers that carry the caller's session, kept by an open relay to authorize it again. */
export function sessionHeaders(headers: Headers): Headers {
  const kept = new Headers()
  for (const name of ['cookie', 'authorization']) {
    const value = headers.get(name)
    if (value) kept.set(name, value)
  }
  return kept
}

/** Bytes a WebSocket holds unsent (`bufferedAmount`; 0 when the runtime does not tell). */
export function bufferedBytes(socket: { bufferedAmount?: unknown } | null | undefined): number {
  const amount = socket?.bufferedAmount
  return typeof amount === 'number' && Number.isFinite(amount) ? amount : 0
}

export function gatewayEnabled(): boolean {
  return process.env.HEIMDALL_REMOTE_DESKTOP_GATEWAY === 'true'
}

/**
 * Host for endpoints registered without one ("the host serving the web UI"): the BFF's own host. It is
 * a loopback address by default, so such endpoints are relayed only when the allow-list names it.
 */
export function defaultTargetHost(): string {
  return process.env.HEIMDALL_REMOTE_DESKTOP_DEFAULT_HOST?.trim() || '127.0.0.1'
}

/**
 * A host name or address in the form the relay's URL gives it (WHATWG URL parsing, as `new WebSocket`
 * does): lower case, IPv4 shorthands such as `0x7f.1` spelled out, IPv6 compressed and without brackets.
 * Empty when it is not a valid host.
 */
export function canonicalHost(host: string | null | undefined): string {
  const h = (host ?? '').trim().toLowerCase().replace(/^\[|\]$/g, '')
  if (!h) return ''
  try {
    return new URL(`ws://${isIP(h) === 6 ? `[${h}]` : h}/`).hostname.replace(/^\[|\]$/g, '')
  } catch {
    return ''
  }
}

function ipv4ToInt(ip: string): number {
  return ip.split('.').reduce((acc, part) => (acc << 8) + Number(part), 0) >>> 0
}

/** The configured allow-list entries, lower case; empty when none is configured. */
export function allowListEntries(allowlist = process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS): string[] {
  return (allowlist || '').split(',').map(e => e.trim().toLowerCase()).filter(Boolean)
}

/** True when `host` matches an entry of the allow-list (IPv4 CIDR or exact host); false without an allow-list. */
export function isAllowedTarget(host: string, allowlist = process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS): boolean {
  const entries = allowListEntries(allowlist)
  const h = canonicalHost(host)
  if (!h) return false
  return entries.some((entry) => {
    const [base, bits] = entry.split('/')
    if (bits === undefined) return canonicalHost(base) === h
    const prefix = Number(bits)
    if (isIP(base!) !== 4 || isIP(h) !== 4 || !(prefix >= 0 && prefix <= 32)) return false
    const mask = prefix === 0 ? 0 : (~0 << (32 - prefix)) >>> 0
    return (ipv4ToInt(base!) & mask) === (ipv4ToInt(h) & mask)
  })
}

/** True when an allow-list entry names `host` itself (the address or host name, or an IPv4 `/32`), not a wider network. */
export function isNamedInAllowList(host: string, allowlist = process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS): boolean {
  const h = canonicalHost(host)
  if (!h) return false
  return allowListEntries(allowlist).some((entry) => {
    const [base, bits] = entry.split('/')
    return canonicalHost(base) === h && (bits === undefined || (bits === '32' && isIP(h) === 4))
  })
}

/**
 * Addresses the relay reaches only when the allow-list names them exactly: loopback, link-local,
 * unspecified, multicast / broadcast, and every address of the BFF host's own interfaces.
 */
export function restrictedAddresses(): BlockList {
  const list = new BlockList()
  list.addSubnet('0.0.0.0', 8, 'ipv4')
  list.addSubnet('127.0.0.0', 8, 'ipv4')
  list.addSubnet('169.254.0.0', 16, 'ipv4')
  list.addSubnet('224.0.0.0', 4, 'ipv4')
  list.addAddress('255.255.255.255', 'ipv4')
  list.addAddress('::', 'ipv6')
  list.addAddress('::1', 'ipv6')
  list.addSubnet('fe80::', 10, 'ipv6')
  list.addSubnet('ff00::', 8, 'ipv6')
  for (const nic of Object.values(networkInterfaces()).flat()) {
    if (!nic?.address) continue
    try {
      list.addAddress(nic.address, isIP(nic.address) === 6 ? 'ipv6' : 'ipv4')
    } catch {
      // An address this runtime cannot parse is no address the relay could connect to either.
    }
  }
  return list
}

const LOOKUP_TIMEOUT_MS = 5000

/** Every address a host name resolves to (as the relay's connection would resolve it). */
async function lookupAddresses(host: string): Promise<string[]> {
  let timer: ReturnType<typeof setTimeout> | undefined
  const timeout = new Promise<never>((_, reject) => {
    timer = setTimeout(() => reject(new Error('DNS lookup timed out')), LOOKUP_TIMEOUT_MS)
  })
  try {
    const results = await Promise.race([lookup(host, { all: true, verbatim: true }), timeout])
    return results.map(r => r.address)
  } finally {
    clearTimeout(timer)
  }
}

export interface GatewayTargetOptions {
  allowlist?: string
  /** Address lookup for host names (tests); defaults to the system resolver. */
  lookupAddresses?: (host: string) => Promise<string[]>
  /** Loopback, link-local and own addresses (tests); defaults to {@link restrictedAddresses}. */
  restricted?: BlockList
}

/**
 * The target policy (fail closed). Returns the URL the relay connects to, or throws {@link GatewayRefusal}:
 * - Without an allow-list only the controller's own reported address (IP address or host name) is relayed to.
 * - With one, only a listed host or an address in a listed IPv4 network.
 * - Loopback, link-local and the BFF host's own addresses only when an entry names them exactly
 *   (`127.0.0.1`, not `127.0.0.0/8` or a wider network), also when a host name resolves to one.
 * A host name that is not listed by name is resolved and checked here, and a ws:// relay connects to the
 * checked address, so a later DNS answer cannot redirect it (wss:// keeps the name for certificate checks).
 */
export async function resolveGatewayTarget(targetUrl: string, controller: ControllerAddress, options: GatewayTargetOptions = {}): Promise<string> {
  const allowlist = options.allowlist ?? process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS
  const url = new URL(targetUrl)
  const host = canonicalHost(url.hostname)
  const named = isNamedInAllowList(host, allowlist)
  if (allowListEntries(allowlist).length > 0) {
    if (!named && !isAllowedTarget(host, allowlist)) {
      throw new GatewayRefusal(403, 'The controller\'s VNC endpoint is outside the networks this gateway may reach.')
    }
  } else {
    const own = [controller.ipAddress, controller.hostname].map(canonicalHost).filter(Boolean)
    if (!own.includes(host)) {
      throw new GatewayRefusal(403, 'The controller\'s VNC endpoint is not the controller\'s own address; HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS must list other targets.')
    }
  }
  if (named) return targetUrl

  let addresses: string[]
  if (isIP(host)) {
    addresses = [host]
  } else {
    addresses = await (options.lookupAddresses ?? lookupAddresses)(host).catch(() => [])
    if (addresses.length === 0) throw new GatewayRefusal(502, 'The controller\'s VNC endpoint does not resolve.')
  }
  const restricted = options.restricted ?? restrictedAddresses()
  if (addresses.some(a => isIP(a) !== 0 && restricted.check(a, isIP(a) === 6 ? 'ipv6' : 'ipv4'))) {
    throw new GatewayRefusal(403, 'The controller\'s VNC endpoint is a loopback, link-local or gateway-host address; HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS must name it to allow it.')
  }
  if (isIP(host) || url.protocol === 'wss:') return targetUrl
  const pinned = addresses[0]!
  url.hostname = isIP(pinned) === 6 ? `[${pinned}]` : pinned
  return url.toString()
}

/** Validates the backend's endpoint and builds the upstream URL; null when it is unusable. */
export function gatewayTargetUrl(raw: unknown, fallbackHost = defaultTargetHost()): string | null {
  if (!raw || typeof raw !== 'object') return null
  const r = raw as Record<string, unknown>
  const port = Number(r.port)
  if (!Number.isInteger(port) || port < 1 || port > 65535) return null
  const host = typeof r.host === 'string' && r.host.trim() ? r.host.trim() : fallbackHost
  if (!HOST_PATTERN.test(host)) return null
  const path = (typeof r.path === 'string' ? r.path : 'websockify').trim().replace(/^\/+/, '')
  if (!PATH_PATTERN.test(path) || path.includes('..') || path.includes('//')) return null
  return `${r.secure === true ? 'wss' : 'ws'}://${host}:${port}/${path}`
}

/** The controller id from `/api/remote-desktop/{id}` (GUIDs only). */
export function controllerIdFromUrl(url: string): string | null {
  const path = new URL(url, 'http://local').pathname
  const id = decodeURIComponent(path.split('/').filter(Boolean).pop() || '')
  return GUID_RE.test(id) ? id : null
}

/**
 * Who may open which target: a signed-in session with `RemoteExecution`, and the controller's
 * registered endpoint as the backend answers it to that caller. Throws {@link GatewayRefusal}.
 * `recheck`: an open relay asking again; the session is read from the database (no cookie cache) and
 * not refreshed, so a relay neither outlives a revoked session nor keeps one alive by itself.
 */
export async function authorizeRemoteDesktop(headers: Headers, controllerId: string, options: { recheck?: boolean } = {}): Promise<GatewayAuthorization> {
  if (!gatewayEnabled()) throw new GatewayRefusal(404, 'The remote-desktop gateway is not enabled on this server.')

  const session = await auth.api.getSession(options.recheck
    ? { headers, query: { disableCookieCache: true, disableRefresh: true } }
    : { headers }).catch(() => null)
  const user = session?.user as { id: string; name?: string; email?: string; role?: string } | undefined
  if (!user?.id || !session?.session?.token) throw new GatewayRefusal(401, 'Authentication required.')
  if (!roleSatisfies(user.role, 'RemoteExecution')) throw new GatewayRefusal(403, 'Remote desktop needs the remote execution permission.')

  const backendHeaders: Record<string, string> = { Authorization: `Bearer ${session.session.token}` }
  const orgId = (session.session as { activeOrganizationId?: string }).activeOrganizationId
  if (orgId) backendHeaders['X-Organization-Id'] = orgId

  let access: { vnc?: unknown; ipAddress?: unknown; hostname?: unknown } | null
  try {
    access = await $fetch<{ vnc?: unknown; ipAddress?: unknown; hostname?: unknown }>(`${backendBaseUrl()}/api/v1/ClientPc/${encodeURIComponent(controllerId)}/remote-access`, { headers: backendHeaders, timeout: 8000 })
  } catch (caught) {
    const err = asFetchError(caught)
    const status = err?.response?.status ?? err?.statusCode
    if (status === 401 || status === 403 || status === 404) throw new GatewayRefusal(status === 401 ? 401 : 404, 'Controller not found.')
    throw new GatewayRefusal(502, 'The Heimdall backend is unavailable.')
  }
  const targetUrl = gatewayTargetUrl(access?.vnc)
  if (!targetUrl) throw new GatewayRefusal(404, 'No VNC endpoint is linked to this controller.')
  const connectUrl = await resolveGatewayTarget(targetUrl, {
    ipAddress: typeof access?.ipAddress === 'string' ? access.ipAddress : null,
    hostname: typeof access?.hostname === 'string' ? access.hostname : null
  })

  return { userId: user.id, userName: user.email || user.name || user.id, controllerId, targetUrl, connectUrl }
}

/** Counts open relays per user (in-process; one Nitro instance). */
export class GatewaySessions {
  private perUser = new Map<string, number>()
  private total = 0

  tryOpen(userId: string): boolean {
    const mine = this.perUser.get(userId) ?? 0
    if (mine >= MAX_SESSIONS_PER_USER || this.total >= MAX_SESSIONS_TOTAL) return false
    this.perUser.set(userId, mine + 1)
    this.total++
    return true
  }

  close(userId: string): void {
    const mine = this.perUser.get(userId) ?? 0
    if (mine <= 0) return
    if (mine === 1) this.perUser.delete(userId)
    else this.perUser.set(userId, mine - 1)
    this.total = Math.max(0, this.total - 1)
  }
}

export const gatewaySessions = new GatewaySessions()
