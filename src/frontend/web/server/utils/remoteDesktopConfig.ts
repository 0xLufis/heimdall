import { parseAddressList, type AddressList } from './addressList'

/**
 * Remote-desktop gateway settings without the authorization code (no Better-Auth import), so the
 * WebSocket server plugin can read them at start-up (server/plugins/websocketServer.ts). The gateway itself
 * is server/utils/remoteDesktopGateway.ts, which re-exports these.
 */

export function gatewayEnabled(): boolean {
  return process.env.HEIMDALL_REMOTE_DESKTOP_GATEWAY === 'true'
}

/** Paths that never render a page (and so never hand the runtime config to a browser). */
const NO_PAGE_PREFIXES = ['/api/', '/_nuxt/', '/hubs/']

/**
 * The browser's switch (`runtimeConfig.public.remoteDesktopGateway`, read by RemoteQuickViewModal) set from
 * the same run-time `HEIMDALL_REMOTE_DESKTOP_GATEWAY` as the relay (server/plugins/remoteDesktopRuntimeConfig.ts,
 * per page request). nuxt.config.ts evaluated it at build time, so a production image built without the
 * variable kept connecting straight to the controllers while the relay was on (and the reverse).
 */
export function shareGatewayFlag(path: string, config: { public: Record<string, unknown> }): void {
  if (NO_PAGE_PREFIXES.some(prefix => path.startsWith(prefix))) return
  config.public.remoteDesktopGateway = gatewayEnabled()
}

/**
 * Host for endpoints registered without one ("the host serving the web UI"): the BFF's own host. It is
 * a loopback address by default, so such endpoints are relayed only when the allow-list names it.
 */
export function defaultTargetHost(): string {
  return process.env.HEIMDALL_REMOTE_DESKTOP_DEFAULT_HOST?.trim() || '127.0.0.1'
}

/**
 * Byte limits of one relay (server/api/remote-desktop/[controllerId].ts). Mutable for tests only.
 * - `maxClientMessageBytes`: noVNC sends RFB in messages of at most 10 KiB (its send queue), so a
 *   larger message is not a viewer; also the WebSocket server's `maxPayload` (server/plugins/websocketServer.ts),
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
 * - `pingIntervalMs`: the viewer's socket is pinged this often; two intervals without a pong end the relay
 *   (a laptop that slept or lost its network sends no FIN, and RFB on a static screen sends nothing).
 * - `maxSessionMs` / `idleTimeoutMs`: override `HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES` /
 *   `HEIMDALL_REMOTE_DESKTOP_IDLE_MINUTES` (tests).
 */
export const relayTimings: { revalidateMs: number; pingIntervalMs: number; maxSessionMs: number | undefined; idleTimeoutMs: number | undefined } = {
  revalidateMs: 60_000,
  pingIntervalMs: 30_000,
  maxSessionMs: undefined,
  idleTimeoutMs: undefined
}

const DEFAULT_MAX_SESSION_MINUTES = 480
const DEFAULT_IDLE_MINUTES = 15

function minutesFromEnv(value: string | undefined, fallback: number): number {
  const minutes = Number(value)
  return (Number.isFinite(minutes) && minutes > 0 ? minutes : fallback) * 60_000
}

/** Longest a relay stays open (`HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES`, default 8 hours). */
export function maxSessionMs(): number {
  return relayTimings.maxSessionMs ?? minutesFromEnv(process.env.HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES, DEFAULT_MAX_SESSION_MINUTES)
}

/**
 * How long a relay may carry no frame in either direction (`HEIMDALL_REMOTE_DESKTOP_IDLE_MINUTES`, default 15):
 * a controller that lost power or its network sends nothing, and the viewer's pings do not cover that leg.
 */
export function idleTimeoutMs(): number {
  return relayTimings.idleTimeoutMs ?? minutesFromEnv(process.env.HEIMDALL_REMOTE_DESKTOP_IDLE_MINUTES, DEFAULT_IDLE_MINUTES)
}

/** The parsed `HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS` (strict: malformed entries are ignored and logged). */
export function targetAllowList(allowlist = process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS): AddressList {
  return parseAddressList(allowlist, { setting: 'HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS', hostNames: true })
}

/**
 * Start-up notice (server/plugins/websocketServer.ts): with the gateway on, malformed allow-list entries are
 * logged now rather than at the first session, and so is what the relay may reach.
 */
export function noteGatewayConfiguration(): void {
  if (!gatewayEnabled()) return
  const list = targetAllowList()
  console.info(list.size > 0
    ? `[remote-desktop] gateway on: relays to the ${list.size} allowed target entr${list.size === 1 ? 'y' : 'ies'} (HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS)`
    : '[remote-desktop] gateway on: relays only to each controller\'s own reported address (HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS is empty)')
}

