import { relayLimits } from './remoteDesktopGateway'

/**
 * The options object Nitro hands to its WebSocket adapter (`nitroApp.h3App.websocket`, crossws): the
 * node adapter creates its `ws` server from `serverOptions` once, after the Nitro plugins ran.
 */
export interface WebSocketAdapterOptions {
  serverOptions?: Record<string, unknown>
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
