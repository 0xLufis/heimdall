import { configureWebSocketServer, refuseUpgradesWithoutRoute, type WebSocketAdapterOptions } from '../utils/websocketServer'
import { noteGatewayConfiguration } from '../utils/remoteDesktopConfig'

/**
 * WebSocket server settings before Nitro creates its adapter (see server/utils/websocketServer.ts): message
 * size limit, and upgrades only on routes with WebSocket hooks (the remote-desktop relay). Also logs the
 * remote-desktop gateway's target configuration at start-up (malformed allow-list entries included).
 */
export default defineNitroPlugin((nitroApp) => {
  const options = nitroApp.h3App.websocket as WebSocketAdapterOptions
  configureWebSocketServer(options)
  refuseUpgradesWithoutRoute(options)
  noteGatewayConfiguration()
})
