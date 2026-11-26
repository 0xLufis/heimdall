import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'

// The hub authenticates with the httpOnly session cookie: the BFF's /hubs pass-through forwards the browser's
// cookie unchanged and adds no credential of its own (the backend validates the cookie, guards cross-site
// requests and authorizes the hub), and the client does not read the cookie from script.
const state = vi.hoisted(() => ({ session: null as any, proxied: [] as Array<{ target: string; headers: Headers }> }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => state.session) } }
}))
import hubsHandler from '~~/server/routes/hubs/[...path]'
import { backendAuthHeaders } from '~~/server/utils/backendProxy'
import { readSessionCookie, SECURE_SESSION_COOKIE_NAME } from '~~/server/utils/sessionCookie'

function event(cookie: string, path = 'maintenance/negotiate', search = '?negotiateVersion=1') {
  const headers: Record<string, string> = { cookie, 'x-organization-id': 'org-evil', host: 'heimdall.test' }
  return {
    context: { params: { path } },
    method: 'POST',
    headers: new Headers(headers),
    path: `/hubs/${path}${search}`,
    node: {
      req: { headers, method: 'POST', url: `/hubs/${path}${search}` },
      res: { statusCode: 200, setHeader: () => {}, getHeader: () => undefined, end: () => {}, write: () => true }
    }
  } as any
}

beforeEach(() => {
  state.proxied = []
  state.session = { session: { token: 'tok-1', activeOrganizationId: 'org-1' }, user: { id: 'u-1' } }
  process.env.BACKEND_API_URL = 'http://backend:5099'
  // h3's proxyRequest sends through the global fetch.
  vi.stubGlobal('fetch', vi.fn(async (target: string, init: RequestInit) => {
    state.proxied.push({ target: String(target), headers: new Headers(init.headers) })
    return new Response('{}', { status: 200, headers: { 'content-type': 'application/json' } })
  }))
})

afterEach(() => vi.unstubAllGlobals())

describe('/hubs/* pass-through', () => {
  it('forwards the browser\'s cookie and adds no bearer or tenant of its own', async () => {
    await hubsHandler(event('better-auth.session_token=tok-1.sig; other=x'))
    const [call] = state.proxied
    expect(call!.target).toBe('http://backend:5099/hubs/maintenance/negotiate?negotiateVersion=1')
    expect(call!.headers.get('cookie')).toBe('better-auth.session_token=tok-1.sig; other=x')
    expect(call!.headers.get('authorization')).toBeNull()
    expect(call!.headers.get('x-heimdall-service-key')).toBeNull()
    expect(call!.headers.get('x-forwarded-host')).toBe('heimdall.test')
  })

  it('drops the machine, automation, service and tenant headers a client sent (review r8 I1)', async () => {
    const e = event('better-auth.session_token=tok-1.sig')
    Object.assign(e.node.req.headers, {
      'x-heimdall-service-key': 'svc',
      'x-heimdall-agent-key': 'agent',
      'x-heimdall-machine-identifier': 'pc-1',
      'x-api-key': 'hmd_x',
      'x-extension-key': 'ext',
      'x-heimdall-workstation-certificate': 'pem',
      'x-forwarded-host': 'evil.example'
    })
    await hubsHandler(e)
    const [call] = state.proxied
    for (const name of ['x-heimdall-service-key', 'x-heimdall-agent-key', 'x-heimdall-machine-identifier', 'x-api-key', 'x-extension-key', 'x-heimdall-workstation-certificate', 'x-organization-id']) {
      expect(call!.headers.get(name), name).toBeNull()
    }
    expect(call!.headers.get('x-forwarded-host')).toBe('heimdall.test')
    expect(call!.headers.get('cookie')).toBe('better-auth.session_token=tok-1.sig')
  })

  it('refuses a path that escapes /hubs', async () => {
    await expect(hubsHandler(event('better-auth.session_token=tok-1.sig', '..%2F..%2Fapi%2Fv1%2Fusers'))).rejects.toMatchObject({ statusCode: 400 })
    expect(state.proxied).toHaveLength(0)
  })
})

describe('secure session cookie (HTTPS deployments)', () => {
  it('is read under the __Secure- name', async () => {
    const e = event(`${SECURE_SESSION_COOKIE_NAME}=tok-2.sig`)
    expect(readSessionCookie(e)).toBe('tok-2.sig')
    state.session = null
    // Without a resolvable session the bare cookie token is still forwarded (the backend decides).
    expect(await backendAuthHeaders(e)).toEqual({ Authorization: 'Bearer tok-2' })
  })
})

describe('SignalR client', () => {
  it('does not read the session cookie from script', () => {
    const source = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/services/maintenance/HeimdallSignalRMaintenanceProvider.ts'), 'utf-8')
    expect(source).not.toContain('document.cookie')
    expect(source).not.toMatch(/accessTokenFactory\s*:/)
    expect(source).toContain('withCredentials: true')
  })
})
