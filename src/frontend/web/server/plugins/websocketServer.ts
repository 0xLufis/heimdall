import { configureWebSocketServer, type WebSocketAdapterOptions } from '../utils/websocketServer'

/** WebSocket server settings before Nitro creates its adapter (see server/utils/websocketServer.ts). */
export default defineNitroPlugin((nitroApp) => {
  configureWebSocketServer(nitroApp.h3App.websocket as WebSocketAdapterOptions)
})
