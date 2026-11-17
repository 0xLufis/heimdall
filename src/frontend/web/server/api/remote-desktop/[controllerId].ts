import { defineWebSocketHandler } from 'h3'
import {
  authorizeRemoteDesktop,
  controllerIdFromUrl,
  gatewaySessions,
  GatewayRefusal,
  type GatewayAuthorization
} from '../../utils/remoteDesktopGateway'

/**
 * `wss://<web UI>/api/remote-desktop/{controllerId}`: noVNC (RFB over WebSocket, subprotocol
 * `binary`) relayed to the controller's registered websockify endpoint. Authorization and the
 * target (and its policy: utils/remoteDesktopGateway.ts, resolveGatewayTarget) are resolved on upgrade;
 * frames are copied both ways unchanged. Opening and closing are logged with user, controller and target.
 */

interface RelayState {
  authorization: GatewayAuthorization
  upstream: WebSocket | null
  pending: Array<ArrayBuffer | Uint8Array | string>
}

const relays = new Map<string, RelayState>()
const MAX_PENDING = 256

function refusal(status: number, message: string): Response {
  return new Response(message, { status, headers: { 'content-type': 'text/plain' } })
}

export default defineWebSocketHandler({
  async upgrade(request) {
    const controllerId = controllerIdFromUrl(request.url)
    if (!controllerId) throw refusal(400, 'A controller id is required.')
    let authorization: GatewayAuthorization
    try {
      authorization = await authorizeRemoteDesktop(request.headers, controllerId)
    } catch (err) {
      const r = err instanceof GatewayRefusal ? err : new GatewayRefusal(500, 'Remote desktop is unavailable.')
      console.warn(`[remote-desktop] refused ${controllerId}: ${r.status} ${r.message}`)
      throw refusal(r.status, r.message)
    }
    // noVNC offers the `binary` subprotocol; the node adapter (ws) selects the first offered one
    // itself, so no Sec-WebSocket-Protocol header is added here (a second one fails the handshake).
    request.context.remoteDesktop = authorization
  },

  open(peer) {
    const authorization = peer.context.remoteDesktop as GatewayAuthorization | undefined
    if (!authorization) {
      peer.close(1008, 'Not authorized')
      return
    }
    if (!gatewaySessions.tryOpen(authorization.userId)) {
      peer.close(1013, 'Too many open remote-desktop sessions')
      return
    }
    const state: RelayState = { authorization, upstream: null, pending: [] }
    relays.set(peer.id, state)
    const via = authorization.connectUrl === authorization.targetUrl ? '' : ` (${authorization.connectUrl})`
    console.info(`[remote-desktop] ${authorization.userName} opened controller ${authorization.controllerId} -> ${authorization.targetUrl}${via}`)

    let upstream: WebSocket
    try {
      upstream = new WebSocket(authorization.connectUrl, ['binary'])
    } catch {
      peer.close(1011, 'Remote endpoint unreachable')
      return
    }
    upstream.binaryType = 'arraybuffer'
    state.upstream = upstream
    upstream.addEventListener('open', () => {
      for (const data of state.pending) upstream.send(data)
      state.pending = []
    })
    upstream.addEventListener('message', (ev: MessageEvent) => {
      peer.send(ev.data instanceof ArrayBuffer ? new Uint8Array(ev.data) : ev.data)
    })
    upstream.addEventListener('close', () => peer.close(1000, 'Remote endpoint closed'))
    upstream.addEventListener('error', () => peer.close(1011, 'Remote endpoint unreachable'))
  },

  message(peer, message) {
    const state = relays.get(peer.id)
    if (!state?.upstream) return
    // RFB is binary; a text frame is forwarded as its bytes.
    const data = message.uint8Array()
    if (state.upstream.readyState === WebSocket.OPEN) {
      state.upstream.send(data)
    } else if (state.pending.length < MAX_PENDING) {
      state.pending.push(data)
    } else {
      peer.close(1013, 'Remote endpoint not ready')
    }
  },

  close(peer) {
    const state = relays.get(peer.id)
    if (!state) return
    relays.delete(peer.id)
    gatewaySessions.close(state.authorization.userId)
    try { state.upstream?.close() } catch { /* already closed */ }
    console.info(`[remote-desktop] ${state.authorization.userName} closed controller ${state.authorization.controllerId}`)
  },

  error(peer) {
    const state = relays.get(peer.id)
    try { state?.upstream?.close() } catch { /* already closed */ }
  }
})
