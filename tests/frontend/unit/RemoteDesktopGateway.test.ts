// @vitest-environment node
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { createServer, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'

// The remote-desktop relay: authorization, target resolution and a real WebSocket round trip.
const state = vi.hoisted(() => ({ session: null as any }))
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => state.session) } } }))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import crossws from 'crossws/adapters/node'
import gatewayRoute from '~~/server/api/remote-desktop/[controllerId]'
import {
  authorizeRemoteDesktop,
  controllerIdFromUrl,
  gatewayTargetUrl,
  isAllowedTarget,
  GatewaySessions,
  MAX_SESSIONS_PER_USER
} from '~~/server/utils/remoteDesktopGateway'
import { buildGatewayWebSocketUrl } from '~/composables/useControllerRemoteAccess'

const PC = '9c0f6a1e-1111-4a6b-8c7d-9e0f1a2b3c4d'
const ORIGINAL_ENV = { ...process.env }
let backendCalls: Array<{ url: string; headers: any }> = []
let remoteAccess: any = null

beforeEach(() => {
  process.env.HEIMDALL_REMOTE_DESKTOP_GATEWAY = 'true'
  process.env.BACKEND_API_URL = 'http://backend.test'
  delete process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS
  state.session = { user: { id: 'u-eng', email: 'eng@plant.test', role: 'engineer' }, session: { token: 'tok', activeOrganizationId: 'org-a' } }
  backendCalls = []
  remoteAccess = { controllerId: PC, vnc: { host: '10.20.30.40', port: 5901, path: 'websockify', secure: false } }
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
    backendCalls.push({ url, headers: opts?.headers })
    if (remoteAccess instanceof Error) throw remoteAccess
    return remoteAccess
  }))
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

describe('gateway authorization and target', () => {
  it('resolves the controller\'s registered endpoint from the backend as the caller', async () => {
    const auth = await authorizeRemoteDesktop(new Headers({ cookie: 'better-auth.session_token=tok.sig' }), PC)
    expect(auth).toMatchObject({ userId: 'u-eng', controllerId: PC, targetUrl: 'ws://10.20.30.40:5901/websockify' })
    expect(backendCalls[0]).toEqual({ url: `http://backend.test/api/v1/ClientPc/${PC}/remote-access`, headers: { Authorization: 'Bearer tok', 'X-Organization-Id': 'org-a' } })
  })

  it('refuses when disabled, without a session, without RemoteExecution, or for a controller the backend hides', async () => {
    const h = new Headers()
    process.env.HEIMDALL_REMOTE_DESKTOP_GATEWAY = 'false'
    await expect(authorizeRemoteDesktop(h, PC)).rejects.toMatchObject({ status: 404 })
    process.env.HEIMDALL_REMOTE_DESKTOP_GATEWAY = 'true'
    state.session = null
    await expect(authorizeRemoteDesktop(h, PC)).rejects.toMatchObject({ status: 401 })
    state.session = { user: { id: 'u-op', role: 'operator' }, session: { token: 't' } }
    await expect(authorizeRemoteDesktop(h, PC)).rejects.toMatchObject({ status: 403 })
    expect(backendCalls).toHaveLength(0)
    state.session = { user: { id: 'u-eng', role: 'engineer' }, session: { token: 't' } }
    remoteAccess = Object.assign(new Error('nf'), { response: { status: 404 } })
    await expect(authorizeRemoteDesktop(h, PC)).rejects.toMatchObject({ status: 404 })
    remoteAccess = { controllerId: PC, vnc: null }
    await expect(authorizeRemoteDesktop(h, PC)).rejects.toMatchObject({ status: 404, message: expect.stringContaining('No VNC endpoint') })
  })

  it('limits targets to the allowlisted networks when one is configured', async () => {
    process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS = '10.99.0.0/16, vnc-gw.plant.local'
    await expect(authorizeRemoteDesktop(new Headers(), PC)).rejects.toMatchObject({ status: 403 })
    expect(isAllowedTarget('10.99.4.2', '10.99.0.0/16')).toBe(true)
    expect(isAllowedTarget('VNC-GW.plant.local', 'vnc-gw.plant.local')).toBe(true)
    expect(isAllowedTarget('10.98.0.1', '10.99.0.0/16')).toBe(false)
    expect(isAllowedTarget('anything', '')).toBe(true)
  })

  it('builds only well-formed upstream URLs and reads GUID controller ids only', () => {
    expect(gatewayTargetUrl({ host: null, port: 8006, path: '/websockify' }, '127.0.0.1')).toBe('ws://127.0.0.1:8006/websockify')
    expect(gatewayTargetUrl({ host: 'ipc-1', port: 443, path: 'vnc', secure: true })).toBe('wss://ipc-1:443/vnc')
    expect(gatewayTargetUrl({ host: 'evil.host/../x', port: 1 })).toBeNull()
    expect(gatewayTargetUrl({ host: 'ipc', port: 70000 })).toBeNull()
    expect(gatewayTargetUrl({ host: 'ipc', port: 1, path: '../admin' })).toBeNull()
    expect(controllerIdFromUrl(`/api/remote-desktop/${PC}?x=1`)).toBe(PC)
    expect(controllerIdFromUrl('/api/remote-desktop/10.0.0.1:5900')).toBeNull()
    expect(buildGatewayWebSocketUrl(PC, { protocol: 'https:', host: 'heimdall.plant' })).toBe(`wss://heimdall.plant/api/remote-desktop/${PC}`)
  })

  it('caps concurrent sessions per user', () => {
    const sessions = new GatewaySessions()
    for (let i = 0; i < MAX_SESSIONS_PER_USER; i++) expect(sessions.tryOpen('u')).toBe(true)
    expect(sessions.tryOpen('u')).toBe(false)
    expect(sessions.tryOpen('v')).toBe(true)
    sessions.close('u')
    expect(sessions.tryOpen('u')).toBe(true)
  })
})

describe('gateway relay (real sockets)', () => {
  let upstream: Server
  let gateway: Server
  const upstreamFrames: number[][] = []
  const sockets = new Set<import('node:stream').Duplex>()
  const track = (server: Server) => server.on('upgrade', (_req, socket) => { sockets.add(socket) })

  async function listen(server: Server): Promise<number> {
    await new Promise<void>(r => server.listen(0, '127.0.0.1', () => r()))
    return (server.address() as AddressInfo).port
  }

  afterEach(async () => {
    for (const socket of sockets) socket.destroy()
    sockets.clear()
    await Promise.all([upstream, gateway].filter(Boolean).map(s => new Promise(r => s.close(() => r(null)))))
  })

  it('relays binary frames both ways to the registered endpoint only', async () => {
    // A websockify stand-in that answers every frame with its bytes reversed.
    const echo = crossws({ hooks: { message(peer, message) { const bytes = [...message.uint8Array()]; upstreamFrames.push([...bytes]); peer.send(new Uint8Array(bytes.reverse())) } } })
    upstream = createServer()
    track(upstream)
    upstream.on('upgrade', (req, socket, head) => echo.handleUpgrade(req, socket, head))
    const upstreamPort = await listen(upstream)
    remoteAccess = { controllerId: PC, vnc: { host: '127.0.0.1', port: upstreamPort, path: 'websockify' } }

    const relay = crossws({ hooks: (gatewayRoute as any).__websocket__ })
    gateway = createServer()
    track(gateway)
    gateway.on('upgrade', (req, socket, head) => relay.handleUpgrade(req, socket, head))
    const gatewayPort = await listen(gateway)

    const client = new WebSocket(`ws://127.0.0.1:${gatewayPort}/api/remote-desktop/${PC}`, ['binary'])
    client.binaryType = 'arraybuffer'
    const reply = new Promise<number[]>((resolve, reject) => {
      client.addEventListener('message', ev => resolve([...new Uint8Array(ev.data as ArrayBuffer)]))
      client.addEventListener('error', () => reject(new Error('client socket error')))
    })
    await new Promise<void>((resolve, reject) => {
      client.addEventListener('open', () => resolve())
      client.addEventListener('error', () => reject(new Error('handshake refused')))
    })
    expect(client.protocol).toBe('binary')
    client.send(new Uint8Array([1, 2, 3]))
    expect(await reply).toEqual([3, 2, 1])
    expect(upstreamFrames).toEqual([[1, 2, 3]])
    client.close()
  })

  it('refuses the upgrade for a caller without RemoteExecution', async () => {
    state.session = { user: { id: 'u-op', role: 'operator' }, session: { token: 't' } }
    const relay = crossws({ hooks: (gatewayRoute as any).__websocket__ })
    gateway = createServer()
    track(gateway)
    gateway.on('upgrade', (req, socket, head) => relay.handleUpgrade(req, socket, head))
    const gatewayPort = await listen(gateway)
    vi.spyOn(console, 'warn').mockImplementation(() => {})

    const client = new WebSocket(`ws://127.0.0.1:${gatewayPort}/api/remote-desktop/${PC}`, ['binary'])
    const outcome = await new Promise<string>(resolve => {
      client.addEventListener('open', () => resolve('open'))
      client.addEventListener('error', () => resolve('refused'))
    })
    expect(outcome).toBe('refused')
    expect(backendCalls).toHaveLength(0)
  })
})
