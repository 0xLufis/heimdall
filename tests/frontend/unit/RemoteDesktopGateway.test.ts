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
import { BlockList } from 'node:net'
import { networkInterfaces } from 'node:os'
import {
  authorizeRemoteDesktop,
  canonicalHost,
  controllerIdFromUrl,
  gatewayTargetUrl,
  isAllowedTarget,
  resolveGatewayTarget,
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
  remoteAccess = { controllerId: PC, ipAddress: '10.20.30.40', hostname: 'IPC-30-40', vnc: { host: '10.20.30.40', port: 5901, path: 'websockify', secure: false } }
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
    expect(auth).toMatchObject({ userId: 'u-eng', controllerId: PC, targetUrl: 'ws://10.20.30.40:5901/websockify', connectUrl: 'ws://10.20.30.40:5901/websockify' })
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
    // An empty allow-list allows nothing (it used to allow everything).
    expect(isAllowedTarget('anything', '')).toBe(false)
    // A listed gateway host serves any controller; it is listed by name, so it is not resolved here.
    remoteAccess = { ...remoteAccess, vnc: { host: 'vnc-gw.plant.local', port: 6080, path: 'websockify' } }
    await expect(authorizeRemoteDesktop(new Headers(), PC)).resolves.toMatchObject({ connectUrl: 'ws://vnc-gw.plant.local:6080/websockify' })
  })

  describe('target policy (fail closed)', () => {
    const own = { ipAddress: '10.20.30.40', hostname: 'IPC-30-40' }
    const noRestricted = new BlockList()
    const lookups: string[] = []
    const resolvesTo = (...addresses: string[]) => async (host: string) => { lookups.push(host); return addresses }
    beforeEach(() => { lookups.length = 0 })

    it('without an allow-list relays only to the controller\'s own reported address', async () => {
      await expect(resolveGatewayTarget('ws://10.20.30.40:5901/websockify', own, { allowlist: '' })).resolves.toBe('ws://10.20.30.40:5901/websockify')
      // Another tenant's controller, the BFF's loopback and anything else the endpoint names: refused.
      await expect(resolveGatewayTarget('ws://10.20.5.17:6080/websockify', own, { allowlist: '' })).rejects.toMatchObject({ status: 403, message: expect.stringContaining('own address') })
      await expect(resolveGatewayTarget('ws://127.0.0.1:6379/x', own, { allowlist: '' })).rejects.toMatchObject({ status: 403 })
      await expect(resolveGatewayTarget('ws://10.20.30.40:5901/websockify', {}, { allowlist: '' })).rejects.toMatchObject({ status: 403 })
      // The reported host name counts; it is resolved and the relay connects to the checked address.
      await expect(resolveGatewayTarget('ws://ipc-30-40:5901/websockify', own, { allowlist: '', lookupAddresses: resolvesTo('10.20.30.40'), restricted: noRestricted }))
        .resolves.toBe('ws://10.20.30.40:5901/websockify')
      expect(lookups).toEqual(['ipc-30-40'])
      // wss:// keeps the name so the certificate is checked against it.
      await expect(resolveGatewayTarget('wss://ipc-30-40:443/vnc', own, { allowlist: '', lookupAddresses: resolvesTo('10.20.30.40'), restricted: noRestricted }))
        .resolves.toBe('wss://ipc-30-40:443/vnc')
      await expect(resolveGatewayTarget('ws://ipc-30-40:5901/websockify', own, { allowlist: '', lookupAddresses: resolvesTo() }))
        .rejects.toMatchObject({ status: 502 })
    })

    it('never reaches loopback, link-local or the gateway host\'s own addresses unless an entry names them exactly', async () => {
      // Even as the controller's own reported address, or a host name that resolves to loopback.
      await expect(resolveGatewayTarget('ws://127.0.0.1:8006/websockify', { ipAddress: '127.0.0.1' }, { allowlist: '' })).rejects.toMatchObject({ status: 403, message: expect.stringContaining('loopback') })
      await expect(resolveGatewayTarget('ws://169.254.169.254:80/x', { ipAddress: '169.254.169.254' }, { allowlist: '' })).rejects.toMatchObject({ status: 403 })
      await expect(resolveGatewayTarget('ws://[::1]:5900/x', { ipAddress: '::1' }, { allowlist: '' })).rejects.toMatchObject({ status: 403 })
      await expect(resolveGatewayTarget('ws://rebind.example:6379/x', { hostname: 'rebind.example' }, { allowlist: '', lookupAddresses: resolvesTo('203.0.113.7', '127.0.0.1') }))
        .rejects.toMatchObject({ status: 403 })
      // IPv4 shorthands are what the relay's URL makes of them.
      expect(canonicalHost('0x7f.1')).toBe('127.0.0.1')
      await expect(resolveGatewayTarget(`ws://${new URL('ws://0x7f.1:6379/').host}/x`, { hostname: '0x7f.1' }, { allowlist: '' })).rejects.toMatchObject({ status: 403 })
      // A network entry does not cover them; the exact address does (the dev stack lists 127.0.0.1).
      await expect(resolveGatewayTarget('ws://127.0.0.1:8006/websockify', {}, { allowlist: '127.0.0.0/8' })).rejects.toMatchObject({ status: 403 })
      await expect(resolveGatewayTarget('ws://127.0.0.1:8006/websockify', {}, { allowlist: '127.0.0.1' })).resolves.toBe('ws://127.0.0.1:8006/websockify')
      await expect(resolveGatewayTarget('ws://127.0.0.1:8006/websockify', {}, { allowlist: '127.0.0.1/32' })).resolves.toBe('ws://127.0.0.1:8006/websockify')
      // The BFF host's own interface addresses count as its own, inside a wide allowed network too.
      const ownAddress = Object.values(networkInterfaces()).flat().find(n => n && !n.internal && n.family === 'IPv4')?.address
      if (ownAddress) {
        await expect(resolveGatewayTarget(`ws://${ownAddress}:3000/x`, { ipAddress: ownAddress }, { allowlist: '' })).rejects.toMatchObject({ status: 403 })
        await expect(resolveGatewayTarget(`ws://${ownAddress}:3000/x`, {}, { allowlist: '0.0.0.0/0' })).rejects.toMatchObject({ status: 403 })
      }
    })

    it('refuses a host-less endpoint (the BFF host) without an allow-list entry for the default host', async () => {
      remoteAccess = { ...remoteAccess, vnc: { host: null, port: 8006, path: 'websockify' } }
      await expect(authorizeRemoteDesktop(new Headers(), PC)).rejects.toMatchObject({ status: 403 })
      process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS = '127.0.0.1'
      await expect(authorizeRemoteDesktop(new Headers(), PC)).resolves.toMatchObject({ connectUrl: 'ws://127.0.0.1:8006/websockify' })
    })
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
    // The stand-in listens on loopback, which the relay reaches only when the allow-list names it.
    process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS = '127.0.0.1'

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
