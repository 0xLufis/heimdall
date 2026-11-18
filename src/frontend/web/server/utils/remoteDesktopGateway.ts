import { BlockList, isIP } from 'node:net'
import { networkInterfaces } from 'node:os'
import { lookup } from 'node:dns/promises'
import { auth } from './auth'
import { backendBaseUrl } from './backendBaseUrl'
import { containsAddress, namesAddress, type AddressList } from './addressList'
import { defaultTargetHost, gatewayEnabled, targetAllowList } from './remoteDesktopConfig'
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
 * Opt-in per deployment (`HEIMDALL_REMOTE_DESKTOP_GATEWAY=true`), `RemoteExecution` required. Settings and
 * limits: ./remoteDesktopConfig.ts (no Better-Auth import, read at start-up too).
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

/** How the allow-list covers a canonical host: named exactly (host name, address, IPv4 `/32`), inside a listed network, or not. */
function allowListMatch(list: AddressList, host: string): 'named' | 'network' | 'none' {
  if (!host) return 'none'
  if (list.hostNames.has(host) || namesAddress(list, host)) return 'named'
  return containsAddress(list, host) ? 'network' : 'none'
}

/** True when `host` matches an entry of the allow-list (IPv4 CIDR or exact host); false without an allow-list. */
export function isAllowedTarget(host: string, allowlist = process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS): boolean {
  return allowListMatch(targetAllowList(allowlist), canonicalHost(host)) !== 'none'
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
  const list = targetAllowList(options.allowlist ?? process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS)
  const url = new URL(targetUrl)
  const host = canonicalHost(url.hostname)
  const match = allowListMatch(list, host)
  const named = match === 'named'
  if (list.size > 0) {
    if (match === 'none') {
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

/**
 * Cross-site WebSocket hijacking guard for the upgrade. The browser attaches the session cookie to a
 * WebSocket handshake whatever page opens it (Better-Auth's cookie is SameSite=Lax, so any page on another
 * host of the same site qualifies), but it always names that page in `Origin`. The relay is opened only from
 * the web UI itself: `Origin` must be the configured public origin (`BETTER_AUTH_URL`) or name the host the
 * request was addressed to (`Host`, or a reverse proxy's `X-Forwarded-Host`; neither can be set by a page).
 * A missing or opaque (`null`) origin is refused.
 */
export function isWebUiOrigin(headers: Headers): boolean {
  const origin = headers.get('origin')?.trim()
  if (!origin || origin === 'null') return false
  let url: URL
  try {
    url = new URL(origin)
  } catch {
    return false
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return false
  try {
    if (process.env.BETTER_AUTH_URL && new URL(process.env.BETTER_AUTH_URL).origin === url.origin) return true
  } catch {
    // An unparsable BETTER_AUTH_URL names no origin.
  }
  const hosts = [headers.get('host'), headers.get('x-forwarded-host')?.split(',')[0]]
    .map(h => h?.trim().toLowerCase())
    .filter(Boolean)
  return hosts.includes(url.host.toLowerCase())
}

/** The controller id from `/api/remote-desktop/{id}` (GUIDs only; null for anything else, malformed escapes included). */
export function controllerIdFromUrl(url: string): string | null {
  try {
    const path = new URL(url, 'http://local').pathname
    const id = decodeURIComponent(path.split('/').filter(Boolean).pop() || '')
    return GUID_RE.test(id) ? id : null
  } catch {
    return null
  }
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
    // 403: the caller sees the controller but may not open a session to it (a controller without an organisation:
    // system administrators only, backend OrganizationlessClientPcControl).
    if (status === 403) throw new GatewayRefusal(403, 'Remote sessions to this controller are not allowed for you (a controller without an organisation: system administrators only).')
    if (status === 401 || status === 404) throw new GatewayRefusal(status === 401 ? 401 : 404, 'Controller not found.')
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

  /** Open relays of one user, or of everyone. */
  count(userId?: string): number {
    return userId === undefined ? this.total : this.perUser.get(userId) ?? 0
  }
}

export const gatewaySessions = new GatewaySessions()
