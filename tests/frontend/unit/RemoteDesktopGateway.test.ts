// @vitest-environment node
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { createServer, type Server } from 'node:http'
import { connect as netConnect, createServer as createNetServer, type AddressInfo, type Server as NetServer } from 'node:net'
import type { Duplex } from 'node:stream'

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
  isWebUiOrigin,
  gatewayTargetUrl,
  isAllowedTarget,
  resolveGatewayTarget,
  gatewaySessions,
  GatewaySessions,
  MAX_SESSIONS_PER_USER
} from '~~/server/utils/remoteDesktopGateway'
import { idleTimeoutMs, maxSessionMs, relayLimits, relayTimings } from '~~/server/utils/remoteDesktopConfig'
import { configureWebSocketServer, refuseUpgradesWithoutRoute } from '~~/server/utils/websocketServer'
import { createApp, createRouter, defineEventHandler, toNodeListener } from 'h3'
import { auth } from '~~/server/utils/auth'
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

  it('refuses a session the backend refuses to the caller (a controller without an organisation, not a system administrator)', async () => {
    remoteAccess = Object.assign(new Error('forbidden'), { response: { status: 403 } })
    await expect(authorizeRemoteDesktop(new Headers(), PC)).rejects.toMatchObject({ status: 403, message: expect.stringContaining('system administrators only') })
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

  it('ignores malformed allow-list entries instead of reading them as /0 (fail closed)', async () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    for (const entry of ['10.20.0.0/', '10.20.0.0/0x10', '10.20.0.0/1e1', '10.20.0.0/33', '10.20.0.0/ 16', 'not a host']) {
      expect(isAllowedTarget('8.8.8.8', entry), entry).toBe(false)
      expect(isAllowedTarget('10.20.1.1', entry), entry).toBe(false)
    }
    expect(isAllowedTarget('10.20.1.1', '10.20.0.0/16')).toBe(true)
    expect(isAllowedTarget('10.20.1.1', '10.20.1.5/16')).toBe(true)
    expect(warn.mock.calls.map(c => String(c[0])).filter(m => m.includes('HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS'))).toHaveLength(6)
    // A list of only malformed entries is no allow-list: the relay keeps to the controller's own address.
    await expect(resolveGatewayTarget('ws://10.20.5.17:6080/websockify', { ipAddress: '10.20.30.40' }, { allowlist: '10.20.0.0/' })).rejects.toMatchObject({ status: 403 })
    await expect(resolveGatewayTarget('ws://10.20.30.40:6080/websockify', { ipAddress: '10.20.30.40' }, { allowlist: '10.20.0.0/' })).resolves.toBe('ws://10.20.30.40:6080/websockify')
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

  it('hands the browser the run-time gateway switch, not the build-time one (page requests only)', async () => {
    vi.stubGlobal('defineNitroPlugin', (plugin: unknown) => plugin)
    const config = { public: { remoteDesktopGateway: false } as Record<string, unknown> }
    vi.stubGlobal('useRuntimeConfig', () => config)
    const { default: plugin } = await import('~~/server/plugins/remoteDesktopRuntimeConfig')
    const hooks: Record<string, (event: { path: string }) => void> = {}
    ;(plugin as any)({ hooks: { hook: (name: string, fn: (event: { path: string }) => void) => { hooks[name] = fn } } })

    hooks.request!({ path: '/dashboard/clients/abc' })
    expect(config.public.remoteDesktopGateway).toBe(true)
    process.env.HEIMDALL_REMOTE_DESKTOP_GATEWAY = 'false'
    hooks.request!({ path: '/api/proxy/ClientPc' })
    expect(config.public.remoteDesktopGateway).toBe(true)
    hooks.request!({ path: '/dashboard/clients/abc?tab=remote' })
    expect(config.public.remoteDesktopGateway).toBe(false)
  })

  it('accepts the web UI\'s own origin only', () => {
    const h = (headers: Record<string, string>) => new Headers(headers)
    expect(isWebUiOrigin(h({ host: 'heimdall.plant.example', origin: 'https://heimdall.plant.example' }))).toBe(true)
    expect(isWebUiOrigin(h({ host: 'localhost:3000', origin: 'http://localhost:3000' }))).toBe(true)
    // Behind a reverse proxy that rewrites Host.
    expect(isWebUiOrigin(h({ host: '127.0.0.1:3000', 'x-forwarded-host': 'heimdall.plant.example', origin: 'https://heimdall.plant.example' }))).toBe(true)
    process.env.BETTER_AUTH_URL = 'https://heimdall.plant.example'
    expect(isWebUiOrigin(h({ host: '127.0.0.1:3000', origin: 'https://heimdall.plant.example' }))).toBe(true)
    expect(isWebUiOrigin(h({ host: 'heimdall.plant.example', origin: 'https://wiki.plant.example' }))).toBe(false)
    expect(isWebUiOrigin(h({ host: 'heimdall.plant.example', origin: 'https://heimdall.plant.example.evil.test' }))).toBe(false)
    expect(isWebUiOrigin(h({ host: 'heimdall.plant.example' }))).toBe(false)
    expect(isWebUiOrigin(h({ host: 'heimdall.plant.example', origin: 'null' }))).toBe(false)
    expect(isWebUiOrigin(h({ host: 'heimdall.plant.example', origin: 'file://heimdall.plant.example' }))).toBe(false)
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
  const servers: Array<Server | NetServer> = []
  const sockets = new Set<Duplex>()
  const upstreamFrames: number[][] = []
  const savedLimits = { ...relayLimits }
  const savedTimings = { ...relayTimings }

  afterEach(async () => {
    Object.assign(relayLimits, savedLimits)
    Object.assign(relayTimings, savedTimings)
    for (const socket of sockets) socket.destroy()
    sockets.clear()
    upstreamFrames.length = 0
    // The WebSocket client can leave an idle, never-upgraded HTTP connection behind; drop those too.
    for (const server of servers) (server as Server).closeAllConnections?.()
    await Promise.all(servers.splice(0).map(s => new Promise(r => s.close(() => r(null)))))
  })

  async function listen(server: Server | NetServer): Promise<number> {
    servers.push(server)
    await new Promise<void>(r => server.listen(0, '127.0.0.1', () => r()))
    return (server.address() as AddressInfo).port
  }

  /** Links the controller to a loopback endpoint and lists loopback, which the relay reaches only when named. */
  function linkEndpoint(port: number) {
    remoteAccess = { controllerId: PC, vnc: { host: '127.0.0.1', port, path: 'websockify' } }
    process.env.HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS = '127.0.0.1'
  }

  /** A websockify stand-in; by default it answers every frame with its bytes reversed. */
  async function startUpstream(reply: (bytes: number[]) => Uint8Array = bytes => new Uint8Array([...bytes].reverse())): Promise<number> {
    const echo = crossws({ hooks: { message(peer, message) { const bytes = [...message.uint8Array()]; upstreamFrames.push(bytes); peer.send(reply(bytes)) } } })
    const server = createServer()
    server.on('upgrade', (req, socket, head) => { sockets.add(socket); echo.handleUpgrade(req, socket, head) })
    const port = await listen(server)
    linkEndpoint(port)
    return port
  }

  /** The relay as Nitro serves it; `withServerOptions` adds the BFF's ws server settings (websocketServer plugin). */
  async function startGateway(withServerOptions = false): Promise<number> {
    const options: Record<string, any> = { hooks: (gatewayRoute as any).__websocket__ }
    if (withServerOptions) configureWebSocketServer(options)
    const relay = crossws(options)
    const server = createServer()
    server.on('upgrade', (req, socket, head) => { sockets.add(socket); relay.handleUpgrade(req, socket, head) })
    return listen(server)
  }

  function connect(port: number, path = `/api/remote-desktop/${PC}`, headers?: Record<string, string>) {
    // Node's WebSocket (undici) takes request headers in its init object. A browser sends the page's origin
    // (and its cookies) itself; here the page is served from the gateway's own address unless a test says otherwise.
    const client = new WebSocket(`ws://127.0.0.1:${port}${path}`, { protocols: ['binary'], headers: { origin: `http://127.0.0.1:${port}`, ...headers } } as any)
    client.binaryType = 'arraybuffer'
    const opened = new Promise<boolean>((resolve) => {
      client.addEventListener('open', () => resolve(true))
      client.addEventListener('error', () => resolve(false))
    })
    const closed = new Promise<{ code: number; reason: string }>(resolve => client.addEventListener('close', ev => resolve({ code: ev.code, reason: ev.reason })))
    const nextMessage = () => new Promise<number[]>(resolve => client.addEventListener('message', ev => resolve([...new Uint8Array(ev.data as ArrayBuffer)]), { once: true }))
    return { client, opened, closed, nextMessage }
  }

  it('relays binary frames both ways to the registered endpoint only', async () => {
    await startUpstream()
    const { client, opened, nextMessage } = connect(await startGateway(true))
    expect(await opened).toBe(true)
    expect(client.protocol).toBe('binary')
    const reply = nextMessage()
    client.send(new Uint8Array([1, 2, 3]))
    expect(await reply).toEqual([3, 2, 1])
    expect(upstreamFrames).toEqual([[1, 2, 3]])
    client.close()
  })

  it('refuses the upgrade for a caller without RemoteExecution', async () => {
    state.session = { user: { id: 'u-op', role: 'operator' }, session: { token: 't' } }
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    const { opened } = connect(await startGateway())
    expect(await opened).toBe(false)
    expect(backendCalls).toHaveLength(0)
  })

  /** A raw WebSocket handshake: everything the server sends until it closes the socket. */
  function rawUpgrade(port: number, path: string): Promise<string> {
    return new Promise((resolve, reject) => {
      const socket = netConnect(port, '127.0.0.1', () => {
        socket.write(`GET ${path} HTTP/1.1\r\nHost: 127.0.0.1:${port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n` +
          `Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\nOrigin: http://127.0.0.1:${port}\r\n\r\n`)
      })
      sockets.add(socket)
      let received = ''
      socket.on('data', (chunk) => { received += chunk.toString('latin1') })
      socket.on('close', () => resolve(received))
      socket.on('error', reject)
      setTimeout(() => reject(new Error(`no answer and no close: ${JSON.stringify(received)}`)), 2000)
    })
  }

  it('answers a malformed percent-encoded controller id with 400 and closes the socket (no unhandled rejection)', async () => {
    expect(controllerIdFromUrl('/api/remote-desktop/%ZZ')).toBeNull()
    expect(controllerIdFromUrl('/api/remote-desktop/%E0%A4%A')).toBeNull()
    const port = await startGateway()
    expect(await rawUpgrade(port, '/api/remote-desktop/%ZZ')).toMatch(/^HTTP\/1\.1 400 /)
    expect(await rawUpgrade(port, '/api/remote-desktop/%E0%A4%A')).toMatch(/^HTTP\/1\.1 400 /)
    expect(backendCalls).toHaveLength(0)
  })

  it('refuses an upgrade from a page that is not the web UI (cross-site WebSocket hijacking)', async () => {
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    await startUpstream()
    const port = await startGateway()
    // A page on another host of the same site, a missing origin, an opaque one: refused before any authorization.
    expect(await connect(port, undefined, { origin: 'https://wiki.plant.example' }).opened).toBe(false)
    expect(await connect(port, undefined, { origin: 'null' }).opened).toBe(false)
    expect(backendCalls).toHaveLength(0)
    // The configured public origin is the web UI too.
    process.env.BETTER_AUTH_URL = 'https://heimdall.plant.example'
    const viaPublicOrigin = connect(port, undefined, { origin: 'https://heimdall.plant.example' })
    expect(await viaPublicOrigin.opened).toBe(true)
    viaPublicOrigin.client.close()
  })

  it('refuses a viewer message above the size cap, before the server buffers it', async () => {
    await startUpstream()
    // The ws server limit (maxPayload) refuses it from the frame header.
    const viaServer = connect(await startGateway(true))
    expect(await viaServer.opened).toBe(true)
    viaServer.client.send(new Uint8Array(relayLimits.maxClientMessageBytes + 1))
    expect((await viaServer.closed).code).toBe(1009)
    // The relay checks it too (a runtime without that server option).
    relayLimits.maxClientMessageBytes = 8
    const viaRelay = connect(await startGateway())
    expect(await viaRelay.opened).toBe(true)
    viaRelay.client.send(new Uint8Array(16))
    expect(await viaRelay.closed).toMatchObject({ code: 1009 })
    expect(upstreamFrames).toEqual([])
  })

  it('caps what is queued in bytes while the controller connection opens', async () => {
    // A host that accepts TCP but never answers the WebSocket handshake.
    const stall = createNetServer(socket => { sockets.add(socket) })
    linkEndpoint(await listen(stall))
    relayLimits.maxPendingBytes = 64
    const { client, opened, closed } = connect(await startGateway())
    expect(await opened).toBe(true)
    client.send(new Uint8Array(32))
    client.send(new Uint8Array(32))
    client.send(new Uint8Array(32))
    expect(await closed).toEqual({ code: 1013, reason: 'Remote endpoint not ready' })
  })

  it('closes the relay instead of buffering for a side that does not read', async () => {
    relayLimits.maxBufferedBytes = 4
    // Controller -> viewer: an answer that would leave more than the cap unsent.
    await startUpstream(() => new Uint8Array(8))
    const toViewer = connect(await startGateway())
    expect(await toViewer.opened).toBe(true)
    toViewer.client.send(new Uint8Array([1]))
    expect(await toViewer.closed).toEqual({ code: 1013, reason: 'Remote desktop viewer is not reading' })
    // Viewer -> controller.
    const toController = connect(await startGateway())
    expect(await toController.opened).toBe(true)
    await new Promise(r => setTimeout(r, 50))
    toController.client.send(new Uint8Array(8))
    expect(await toController.closed).toEqual({ code: 1013, reason: 'Remote endpoint is not reading' })
  })

  it('closes the relay on a controller message above its size cap', async () => {
    relayLimits.maxUpstreamMessageBytes = 4
    await startUpstream(() => new Uint8Array(8))
    const { client, opened, closed } = connect(await startGateway())
    expect(await opened).toBe(true)
    client.send(new Uint8Array([1]))
    expect(await closed).toEqual({ code: 1009, reason: 'Remote endpoint message too big' })
  })
  describe('an open relay is authorized again', () => {
    async function openRelay(headers?: Record<string, string>) {
      relayTimings.revalidateMs = 30
      await startUpstream()
      const relay = connect(await startGateway(), undefined, headers)
      expect(await relay.opened).toBe(true)
      return relay
    }
    const noLongerAuthorized = { code: 1008, reason: 'Remote desktop session is no longer authorized' }
    beforeEach(() => { vi.spyOn(console, 'warn').mockImplementation(() => {}) })

    it('with the session it was opened with, read from the database and not refreshed', async () => {
      const relay = await openRelay({ cookie: 'better-auth.session_token=tok.sig' })
      await new Promise(r => setTimeout(r, 120))
      const reply = relay.nextMessage()
      relay.client.send(new Uint8Array([7, 8]))
      expect(await reply).toEqual([8, 7])
      const rechecks = vi.mocked(auth.api.getSession).mock.calls.filter(([arg]: any[]) => arg?.query?.disableCookieCache)
      expect(rechecks.length).toBeGreaterThan(0)
      expect((rechecks[0]![0] as any).query).toEqual({ disableCookieCache: true, disableRefresh: true })
      expect((rechecks[0]![0] as any).headers.get('cookie')).toBe('better-auth.session_token=tok.sig')
      relay.client.close()
    })

    it('closes it when the session is revoked', async () => {
      const relay = await openRelay()
      state.session = null
      expect(await relay.closed).toEqual(noLongerAuthorized)
    })

    it('closes it when the user loses RemoteExecution', async () => {
      const relay = await openRelay()
      state.session = { ...state.session, user: { ...state.session.user, role: 'operator' } }
      expect(await relay.closed).toEqual(noLongerAuthorized)
    })

    it('closes it when the controller is no longer visible or its endpoint changed', async () => {
      const hidden = await openRelay()
      remoteAccess = Object.assign(new Error('nf'), { response: { status: 404 } })
      expect(await hidden.closed).toEqual(noLongerAuthorized)

      const moved = await openRelay()
      remoteAccess = { ...remoteAccess, vnc: { ...remoteAccess.vnc, port: remoteAccess.vnc.port + 1 } }
      expect(await moved.closed).toEqual(noLongerAuthorized)
    })

    it('tolerates one check the backend cannot answer, not two', async () => {
      const relay = await openRelay()
      const linked = remoteAccess
      remoteAccess = Object.assign(new Error('down'), { response: { status: 502 } })
      await new Promise(r => setTimeout(r, 45))
      remoteAccess = linked
      await new Promise(r => setTimeout(r, 90))
      const reply = relay.nextMessage()
      relay.client.send(new Uint8Array([1, 2]))
      expect(await reply).toEqual([2, 1])
      remoteAccess = Object.assign(new Error('down'), { response: { status: 502 } })
      expect(await relay.closed).toEqual(noLongerAuthorized)
    })

    it('closes it at the maximum session duration', async () => {
      relayTimings.maxSessionMs = 80
      relayTimings.revalidateMs = 60_000
      await startUpstream()
      const relay = connect(await startGateway())
      expect(await relay.opened).toBe(true)
      expect(await relay.closed).toEqual({ code: 1008, reason: 'Remote desktop session reached its maximum duration' })
    })

    it('reads the maximum duration from HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES (default 8 hours)', () => {
      expect(maxSessionMs()).toBe(480 * 60_000)
      process.env.HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES = '30'
      expect(maxSessionMs()).toBe(30 * 60_000)
      process.env.HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES = 'zero'
      expect(maxSessionMs()).toBe(480 * 60_000)
    })
  })
  describe('upgrades on the Nitro app: only routes with WebSocket hooks accept one', () => {
    /** The BFF's h3 app in miniature: an ordinary hub route and the relay, with the websocketServer plugin applied. */
    async function startApp(applyPlugin = true): Promise<number> {
      const router = createRouter()
      router.use('/hubs/**', defineEventHandler(() => 'negotiate'))
      router.use('/api/remote-desktop/:controllerId', gatewayRoute as any)
      const app = createApp()
      app.use(router)
      const options = app.websocket as Record<string, any>
      if (applyPlugin) {
        configureWebSocketServer(options)
        refuseUpgradesWithoutRoute(options)
      }
      const adapter = crossws(options)
      const server = createServer(toNodeListener(app))
      server.on('upgrade', (req, socket, head) => { sockets.add(socket); adapter.handleUpgrade(req, socket, head) })
      return listen(server)
    }

    it('refuses /hubs/* and unknown paths, so a hub client falls back to SSE / long polling', async () => {
      const port = await startApp()
      expect(await connect(port, '/hubs/maintenance?id=abc').opened).toBe(false)
      expect(await connect(port, '/no-such-route').opened).toBe(false)
      // The relay still upgrades and relays.
      await startUpstream()
      const relay = connect(port)
      expect(await relay.opened).toBe(true)
      const reply = relay.nextMessage()
      relay.client.send(new Uint8Array([4, 5]))
      expect(await reply).toEqual([5, 4])
      relay.client.close()
    })

    it('(without the plugin, h3 + crossws accept an upgrade on any path: the defect it fixes)', async () => {
      const port = await startApp(false)
      const hub = connect(port, '/hubs/maintenance?id=abc')
      expect(await hub.opened).toBe(true)
      hub.client.close()
    })
  })
  describe('dead legs free their slots', () => {
    it('cuts off a viewer that stops answering pings (a laptop that slept or lost its network)', async () => {
      relayTimings.pingIntervalMs = 25
      await startUpstream()
      const port = await startGateway()
      // A client that completes the handshake and then reads nothing and answers no ping.
      const silent = netConnect(port, '127.0.0.1', () => {
        silent.write(`GET /api/remote-desktop/${PC} HTTP/1.1\r\nHost: 127.0.0.1:${port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n` +
          `Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Protocol: binary\r\nOrigin: http://127.0.0.1:${port}\r\n\r\n`)
      })
      sockets.add(silent)
      silent.on('error', () => {})
      let answer = ''
      silent.on('data', (chunk) => { answer += chunk.toString('latin1') })
      const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
      await vi.waitFor(() => expect(answer).toMatch(/^HTTP\/1\.1 101 /), { timeout: 2000, interval: 10 })
      await vi.waitFor(() => expect(gatewaySessions.count('u-eng')).toBe(1), { timeout: 2000, interval: 10 })
      await new Promise<void>(resolve => silent.on('close', () => resolve()))
      await vi.waitFor(() => expect(gatewaySessions.count('u-eng')).toBe(0), { timeout: 2000, interval: 10 })
      expect(warn.mock.calls.some(c => String(c[0]).includes('stopped answering'))).toBe(true)
    })

    it('keeps a viewer that answers pings and sends frames; closes a relay that carries no frame for the idle time', async () => {
      relayTimings.pingIntervalMs = 20
      relayTimings.idleTimeoutMs = 120
      await startUpstream()
      const port = await startGateway()
      const active = connect(port)
      expect(await active.opened).toBe(true)
      let replies = 0
      active.client.addEventListener('message', () => { replies++ })
      for (let i = 0; i < 8; i++) {
        active.client.send(new Uint8Array([i]))
        await new Promise(r => setTimeout(r, 40))
      }
      expect(active.client.readyState).toBe(WebSocket.OPEN)
      expect(replies).toBe(8)
      // Pings are answered, but no frame flows any more: idle.
      expect(await active.closed).toEqual({ code: 1000, reason: 'Remote desktop session was idle' })
      await vi.waitFor(() => expect(gatewaySessions.count('u-eng')).toBe(0), { timeout: 2000, interval: 10 })
    })

    it('reads the idle time from HEIMDALL_REMOTE_DESKTOP_IDLE_MINUTES (default 15 minutes)', () => {
      expect(idleTimeoutMs()).toBe(15 * 60_000)
      process.env.HEIMDALL_REMOTE_DESKTOP_IDLE_MINUTES = '5'
      expect(idleTimeoutMs()).toBe(5 * 60_000)
    })
  })
})
