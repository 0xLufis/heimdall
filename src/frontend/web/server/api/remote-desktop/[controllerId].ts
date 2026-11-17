import { defineWebSocketHandler } from 'h3'
import {
  authorizeRemoteDesktop,
  bufferedBytes,
  controllerIdFromUrl,
  gatewaySessions,
  GatewayRefusal,
  isWebUiOrigin,
  sessionHeaders,
  type GatewayAuthorization
} from '../../utils/remoteDesktopGateway'
import { maxSessionMs, relayLimits, relayTimings } from '../../utils/remoteDesktopConfig'

/**
 * `wss://<web UI>/api/remote-desktop/{controllerId}`: noVNC (RFB over WebSocket, subprotocol
 * `binary`) relayed to the controller's registered websockify endpoint. Authorization and the
 * target (and its policy: utils/remoteDesktopGateway.ts, resolveGatewayTarget) are resolved on upgrade, which
 * only the web UI's own pages may make (`Origin`, isWebUiOrigin);
 * frames are copied both ways unchanged. Opening and closing are logged with user, controller and target.
 * Each direction is bounded (`relayLimits`): message size, what is queued while the controller connection
 * opens, and what a socket may hold unsent; a side that exceeds them closes the relay. An open relay is
 * authorized again every minute with the upgrade's session (`relayTimings`): a revoked or expired session,
 * a lost `RemoteExecution`, a controller the caller no longer sees or a changed endpoint closes it (1008),
 * and so does `HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES` (default 8 hours).
 */

interface RelayState {
  authorization: GatewayAuthorization
  upstream: WebSocket | null
  pending: Uint8Array[]
  pendingBytes: number
  /** Set once the relay is being closed: the controller socket's own close / error events then change nothing. */
  closing: boolean
  /** The upgrade's session headers, to authorize the open relay again. */
  headers: Headers
  timers: Array<ReturnType<typeof setTimeout>>
  rechecking: boolean
  /** Consecutive re-checks that could not reach the backend (one is tolerated: a backend restart). */
  unverified: number
}

const relays = new Map<string, RelayState>()

/** The crossws peer of the viewer's socket (typed through h3, which re-exports no crossws types). */
type Peer = Parameters<NonNullable<Parameters<typeof defineWebSocketHandler>[0]['open']>>[0]

function stopTimers(state: RelayState): void {
  for (const timer of state.timers) clearTimeout(timer)
  state.timers = []
}

/** Ends a relay: the viewer gets `code` and `reason` (the first close wins), the controller connection is closed. */
function closeRelay(peer: Peer, state: RelayState | undefined, code: number, reason: string): void {
  if (state) {
    if (state.closing) return
    state.closing = true
    stopTimers(state)
  }
  try { peer.close(code, reason) } catch { /* already closed */ }
  try { state?.upstream?.close() } catch { /* already closed */ }
}

/** Timers do not keep the process alive (graceful shutdown). */
function unrefTimer<T extends ReturnType<typeof setTimeout>>(timer: T): T {
  (timer as { unref?: () => void }).unref?.()
  return timer
}

/** Authorizes an open relay again with the session it was opened with; closes it when that fails. */
async function recheck(peer: Peer, state: RelayState): Promise<void> {
  if (state.closing || state.rechecking) return
  state.rechecking = true
  const { authorization } = state
  try {
    const fresh = await authorizeRemoteDesktop(state.headers, authorization.controllerId, { recheck: true })
    if (fresh.userId !== authorization.userId || fresh.targetUrl !== authorization.targetUrl) {
      throw new GatewayRefusal(409, 'The controller\'s VNC endpoint or the session\'s user changed.')
    }
    state.unverified = 0
  } catch (err) {
    const r = err instanceof GatewayRefusal ? err : new GatewayRefusal(500, 'Remote desktop is unavailable.')
    if (state.closing) return
    // A backend that cannot be asked (restart) is tolerated once; a refusal closes at once.
    if (r.status >= 500 && ++state.unverified < 2) return
    console.warn(`[remote-desktop] closing ${authorization.userName}'s session on controller ${authorization.controllerId}: ${r.status} ${r.message}`)
    closeRelay(peer, state, 1008, 'Remote desktop session is no longer authorized')
  } finally {
    state.rechecking = false
  }
}

function byteLength(data: Uint8Array | string): number {
  return typeof data === 'string' ? Buffer.byteLength(data) : data.byteLength
}

function refusal(status: number, message: string): Response {
  return new Response(message, { status, headers: { 'content-type': 'text/plain' } })
}

type UpgradeRequest = Parameters<NonNullable<Parameters<typeof defineWebSocketHandler>[0]['upgrade']>>[0]

/** Decides an upgrade; throws the refusal Response. */
async function authorizeUpgrade(request: UpgradeRequest): Promise<void> {
  // Only the web UI's own pages may open a relay (cross-site WebSocket hijacking).
  if (!isWebUiOrigin(request.headers)) {
    console.warn(`[remote-desktop] refused an upgrade from origin ${JSON.stringify(request.headers.get('origin'))}`)
    throw refusal(403, 'Remote desktop connections are accepted from the Heimdall web UI only.')
  }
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
  request.context.remoteDesktopSession = sessionHeaders(request.headers)
}

export default defineWebSocketHandler({
  async upgrade(request) {
    // Every outcome is a response: crossws rethrows anything that is not a Response, which Nitro's upgrade
    // listener leaves unhandled, and the client's socket then stays open with no answer.
    try {
      await authorizeUpgrade(request)
    } catch (err) {
      if (err instanceof Response) throw err
      console.error('[remote-desktop] upgrade failed:', err)
      throw refusal(500, 'Remote desktop is unavailable.')
    }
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
    const state: RelayState = {
      authorization,
      upstream: null,
      pending: [],
      pendingBytes: 0,
      closing: false,
      headers: (peer.context.remoteDesktopSession as Headers | undefined) ?? new Headers(),
      timers: [],
      rechecking: false,
      unverified: 0
    }
    relays.set(peer.id, state)
    state.timers.push(
      unrefTimer(setInterval(() => void recheck(peer, state), relayTimings.revalidateMs)),
      unrefTimer(setTimeout(() => closeRelay(peer, state, 1008, 'Remote desktop session reached its maximum duration'), maxSessionMs()))
    )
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
    stopTimers(state)
    try { state.upstream?.close() } catch { /* already closed */ }
    console.info(`[remote-desktop] ${state.authorization.userName} closed controller ${state.authorization.controllerId}`)
  },

  error(peer) {
    const state = relays.get(peer.id)
    if (state) {
      state.closing = true
      stopTimers(state)
    }
    try { state?.upstream?.close() } catch { /* already closed */ }
  }
})
