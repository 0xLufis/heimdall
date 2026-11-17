import type { App } from 'h3'
import { relayLimits } from './remoteDesktopConfig'

/** h3's route lookup for the adapter: the matched route's WebSocket hooks, `{}` for a route without any. */
type ResolveHooks = NonNullable<App['websocket']['resolve']>

/**
 * The options object Nitro hands to its WebSocket adapter (`nitroApp.h3App.websocket`, crossws): the
 * node adapter creates its `ws` server from `serverOptions` once, after the Nitro plugins ran.
 */
export interface WebSocketAdapterOptions {
  serverOptions?: Record<string, unknown>
  resolve?: ResolveHooks
}

/** Hooks for a path without a WebSocket route: the upgrade is answered 404 and the socket closed. */
const REFUSE_UPGRADE = Object.freeze({ upgrade: () => new Response('Not Found', { status: 404, headers: { 'content-type': 'text/plain' } }) })

/**
 * Only routes with WebSocket hooks accept an upgrade. h3 resolves every other path to empty hooks, which
 * crossws takes as "accept": with Nitro's WebSocket support on, the BFF answered 101 on any path and then
 * ignored the socket, so a SignalR WebSocket to `/hubs/*` through the BFF "connected" to nothing instead of
 * failing and falling back to Server-Sent Events / long polling (no live updates), and anyone could hold idle
 * sockets open on arbitrary paths. Such upgrades are now refused (404).
 */
export function refuseUpgradesWithoutRoute(options: WebSocketAdapterOptions): void {
  const resolve = options.resolve
  if (typeof resolve !== 'function') return
  options.resolve = async (info) => {
    const hooks = await resolve(info)
    return hooks && typeof hooks === 'object' && Object.keys(hooks).length > 0 ? hooks : REFUSE_UPGRADE
  }
}

/**
 * The BFF's WebSocket server settings (server/plugins/websocketServer.ts). `maxPayload`: the only WebSocket
 * route is the remote-desktop relay, whose viewer messages are small (`relayLimits.maxClientMessageBytes`);
 * `ws` refuses a larger message from its frame header (close 1009) instead of buffering it first (its
 * default is 100 MiB).
 */
export function configureWebSocketServer(options: WebSocketAdapterOptions): void {
  options.serverOptions = { ...options.serverOptions, maxPayload: relayLimits.maxClientMessageBytes }
}
