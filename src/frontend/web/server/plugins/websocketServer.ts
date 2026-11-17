import { configureWebSocketServer, type WebSocketAdapterOptions } from '../utils/websocketServer'
import { noteGatewayConfiguration } from '../utils/remoteDesktopConfig'

/**
 * WebSocket server settings before Nitro creates its adapter (see server/utils/websocketServer.ts), and the
 * remote-desktop gateway's target configuration logged at start-up (malformed allow-list entries included).
 */
export default defineNitroPlugin((nitroApp) => {
  configureWebSocketServer(nitroApp.h3App.websocket as WebSocketAdapterOptions)
  noteGatewayConfiguration()
})
