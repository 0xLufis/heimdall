import { isIP } from 'node:net'
import { auth } from './auth'
import { backendBaseUrl } from './backendBaseUrl'
import { roleSatisfies } from '../../app/utils/roles'
import { asFetchError } from '../../app/utils/fetchError'

/**
 * Remote-desktop gateway: an authenticated WebSocket relay in the BFF for noVNC, so controllers on
 * OT VLANs are reachable through the web UI's origin without exposing their VNC / websockify ports
 * to operator workstations (`server/api/remote-desktop/[controllerId].ts`).
 *
 * Not an open proxy: the browser names only a controller id. The BFF resolves that controller's
 * registered endpoint from the backend AS THE CALLER (`GET /api/v1/ClientPc/{id}/remote-access`:
 * 404 outside the caller's organisation) and relays to exactly that endpoint. Opt-in per
 * deployment (`HEIMDALL_REMOTE_DESKTOP_GATEWAY=true`), `RemoteExecution` required, and
 * `HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS` (IPv4 CIDRs / host names) can pin the reachable networks.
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
  targetUrl: string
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

export function gatewayEnabled(): boolean {
  return process.env.HEIMDALL_REMOTE_DESKTOP_GATEWAY === 'true'
}

/** Host for endpoints registered without one ("the host serving the web UI"): the BFF's own host. */
export function defaultTargetHost(): string {
  return process.env.HEIMDALL_REMOTE_DESKTOP_DEFAULT_HOST?.trim() || '127.0.0.1'
}

function ipv4ToInt(ip: string): number {
  return ip.split('.').reduce((acc, part) => (acc << 8) + Number(part), 0) >>> 0
}

/** True when `host` may be relayed to: no allowlist configured, or it matches an IPv4 CIDR / host name in it. */
export function isAllowedTarget(host: string, allowlist = process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS): boolean {
  const entries = (allowlist || '').split(',').map(e => e.trim().toLowerCase()).filter(Boolean)
  if (entries.length === 0) return true
  const h = host.toLowerCase().replace(/^\[|\]$/g, '')
  return entries.some((entry) => {
    const [base, bits] = entry.split('/')
    if (bits === undefined) return base === h
    const prefix = Number(bits)
    if (isIP(base!) !== 4 || isIP(h) !== 4 || !(prefix >= 0 && prefix <= 32)) return false
    const mask = prefix === 0 ? 0 : (~0 << (32 - prefix)) >>> 0
    return (ipv4ToInt(base!) & mask) === (ipv4ToInt(h) & mask)
  })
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
 */
export async function authorizeRemoteDesktop(headers: Headers, controllerId: string): Promise<GatewayAuthorization> {
  if (!gatewayEnabled()) throw new GatewayRefusal(404, 'The remote-desktop gateway is not enabled on this server.')

  const session = await auth.api.getSession({ headers }).catch(() => null)
  const user = session?.user as { id: string; name?: string; email?: string; role?: string } | undefined
  if (!user?.id || !session?.session?.token) throw new GatewayRefusal(401, 'Authentication required.')
  if (!roleSatisfies(user.role, 'RemoteExecution')) throw new GatewayRefusal(403, 'Remote desktop needs the remote execution permission.')

  const backendHeaders: Record<string, string> = { Authorization: `Bearer ${session.session.token}` }
  const orgId = (session.session as { activeOrganizationId?: string }).activeOrganizationId
  if (orgId) backendHeaders['X-Organization-Id'] = orgId

  let access: { vnc?: unknown } | null
  try {
    access = await $fetch<{ vnc?: unknown }>(`${backendBaseUrl()}/api/v1/ClientPc/${encodeURIComponent(controllerId)}/remote-access`, { headers: backendHeaders, timeout: 8000 })
  } catch (caught) {
    const err = asFetchError(caught)
    const status = err?.response?.status ?? err?.statusCode
    if (status === 401 || status === 403 || status === 404) throw new GatewayRefusal(status === 401 ? 401 : 404, 'Controller not found.')
    throw new GatewayRefusal(502, 'The Heimdall backend is unavailable.')
  }
  const targetUrl = gatewayTargetUrl(access?.vnc)
  if (!targetUrl) throw new GatewayRefusal(404, 'No VNC endpoint is linked to this controller.')
  const targetHost = new URL(targetUrl).hostname
  if (!isAllowedTarget(targetHost)) throw new GatewayRefusal(403, 'The controller\'s VNC endpoint is outside the networks this gateway may reach.')

  return { userId: user.id, userName: user.email || user.name || user.id, controllerId, targetUrl }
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
