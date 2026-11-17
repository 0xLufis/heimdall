import { defineWebSocketHandler } from 'h3'
import {
  authorizeRemoteDesktop,
  bufferedBytes,
  controllerIdFromUrl,
  gatewaySessions,
  GatewayRefusal,
  relayLimits,
  type GatewayAuthorization
} from '../../utils/remoteDesktopGateway'

/**
 * `wss://<web UI>/api/remote-desktop/{controllerId}`: noVNC (RFB over WebSocket, subprotocol
 * `binary`) relayed to the controller's registered websockify endpoint. Authorization and the
 * target (and its policy: utils/remoteDesktopGateway.ts, resolveGatewayTarget) are resolved on upgrade;
 * frames are copied both ways unchanged. Opening and closing are logged with user, controller and target.
 * Each direction is bounded (`relayLimits`): message size, what is queued while the controller connection
 * opens, and what a socket may hold unsent; a side that exceeds them closes the relay.
 */

interface RelayState {
  authorization: GatewayAuthorization
  upstream: WebSocket | null
  pending: Uint8Array[]
  pendingBytes: number
  /** Set once the relay is being closed: the controller socket's own close / error events then change nothing. */
  closing: boolean
}

const relays = new Map<string, RelayState>()

/** The crossws peer of the viewer's socket (typed through h3, which re-exports no crossws types). */
type Peer = Parameters<NonNullable<Parameters<typeof defineWebSocketHandler>[0]['open']>>[0]

/** Ends a relay: the viewer gets `code` and `reason` (the first close wins), the controller connection is closed. */
function closeRelay(peer: Peer, state: RelayState | undefined, code: number, reason: string): void {
  if (state) {
    if (state.closing) return
    state.closing = true
  }
  try { peer.close(code, reason) } catch { /* already closed */ }
  try { state?.upstream?.close() } catch { /* already closed */ }
}

function byteLength(data: Uint8Array | string): number {
  return typeof data === 'string' ? Buffer.byteLength(data) : data.byteLength
}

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
    const state: RelayState = { authorization, upstream: null, pending: [], pendingBytes: 0, closing: false }
    relays.set(peer.id, state)
    const via = authorization.connectUrl === authorization.targetUrl ? '' : ` (${authorization.connectUrl})`
    console.info(`[remote-desktop] ${authorization.userName} opened controller ${authorization.controllerId} -> ${authorization.targetUrl}${via}`)

    let upstream: WebSocket
    try {
      upstream = new WebSocket(authorization.connectUrl, ['binary'])
    } catch {
      closeRelay(peer, state, 1011, 'Remote endpoint unreachable')
      return
    }
    upstream.binaryType = 'arraybuffer'
    state.upstream = upstream
    upstream.addEventListener('open', () => {
      for (const data of state.pending) upstream.send(data)
      state.pending = []
      state.pendingBytes = 0
    })
    upstream.addEventListener('message', (ev: MessageEvent) => {
      const data: Uint8Array | string = ev.data instanceof ArrayBuffer ? new Uint8Array(ev.data) : ev.data
      const size = byteLength(data)
      if (size > relayLimits.maxUpstreamMessageBytes) {
        closeRelay(peer, state, 1009, 'Remote endpoint message too big')
        return
      }
      if (bufferedBytes(peer.websocket) + size > relayLimits.maxBufferedBytes) {
        closeRelay(peer, state, 1013, 'Remote desktop viewer is not reading')
        return
      }
      peer.send(data)
    })
    upstream.addEventListener('close', () => closeRelay(peer, state, 1000, 'Remote endpoint closed'))
    upstream.addEventListener('error', () => closeRelay(peer, state, 1011, 'Remote endpoint unreachable'))
  },

  message(peer, message) {
    const state = relays.get(peer.id)
    if (!state?.upstream) return
    // RFB is binary; a text frame is forwarded as its bytes.
    const data = message.uint8Array()
    if (data.byteLength > relayLimits.maxClientMessageBytes) {
      closeRelay(peer, state, 1009, 'Message too big')
      return
    }
    if (state.upstream.readyState === WebSocket.OPEN) {
      if (bufferedBytes(state.upstream) + data.byteLength > relayLimits.maxBufferedBytes) {
        closeRelay(peer, state, 1013, 'Remote endpoint is not reading')
        return
      }
      state.upstream.send(data)
    } else if (state.pending.length < relayLimits.maxPendingMessages && state.pendingBytes + data.byteLength <= relayLimits.maxPendingBytes) {
      state.pending.push(data)
      state.pendingBytes += data.byteLength
    } else {
      closeRelay(peer, state, 1013, 'Remote endpoint not ready')
    }
  },

  close(peer) {
    const state = relays.get(peer.id)
    if (!state) return
    relays.delete(peer.id)
    gatewaySessions.close(state.authorization.userId)
    state.closing = true
    try { state.upstream?.close() } catch { /* already closed */ }
    console.info(`[remote-desktop] ${state.authorization.userName} closed controller ${state.authorization.controllerId}`)
  },

  error(peer) {
    const state = relays.get(peer.id)
    if (state) state.closing = true
    try { state?.upstream?.close() } catch { /* already closed */ }
  }
})
