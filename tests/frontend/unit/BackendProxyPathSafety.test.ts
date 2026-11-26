import { describe, it, expect, vi } from 'vitest'

// backendProxy imports the Better-Auth instance; the sanitizer under test is pure.
const getSession = vi.hoisted(() => vi.fn())
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession } } }))

import { sanitizeProxyPath } from '~~/server/utils/backendProxy'

describe('sanitizeProxyPath', () => {
  it('passes through ordinary nested paths', () => {
    expect(sanitizeProxyPath('scripts/42/execute')).toBe('scripts/42/execute')
    expect(sanitizeProxyPath('templates/3f2b-1c')).toBe('templates/3f2b-1c')
    expect(sanitizeProxyPath('')).toBe('')
    expect(sanitizeProxyPath(undefined)).toBe('')
  })

  it('collapses duplicate slashes', () => {
    expect(sanitizeProxyPath('a//b/')).toBe('a/b')
  })

  it.each([
    '../admin',
    'scripts/../../users',
    '..%2F..%2Fadmin',
    '%2e%2e/secret',
    'a/%2e/b',
    'a\\..\\b',
    'a%5c..%5cb',
    'a/%00/b',
    '%252e%252e/x',
    'a/<script>',
    '%E0%A4%A',
  ])('rejects traversal / unsafe input %s', (input) => {
    expect(sanitizeProxyPath(input)).toBeNull()
  })

  it('decodes each segment on its own, so an encoded separator never splits an id into segments', () => {
    // A caller's `AgentCommand/${encodeURIComponent(id)}/update-config` with id `a/b` or `a\b`.
    expect(sanitizeProxyPath(`AgentCommand/${encodeURIComponent('a/b')}/update-config`)).toBeNull()
    expect(sanitizeProxyPath(`AgentCommand/${encodeURIComponent('a\\b')}/update-config`)).toBeNull()
    expect(sanitizeProxyPath('tickets/a%2fb')).toBeNull()
    // An encoded ordinary character stays in its segment.
    expect(sanitizeProxyPath('tickets/%41BC/comments')).toBe('tickets/ABC/comments')
    expect(sanitizeProxyPath('users/a%40b.test')).toBe('users/a%40b.test')
  })
})

describe('backendRequest path safety', () => {
  it('refuses an id with an encoded slash with 400 and never calls the backend', async () => {
    const fetchSpy = vi.fn()
    vi.stubGlobal('$fetch', fetchSpy)
    try {
      const { backendRequest } = await import('~~/server/utils/backendFetch')
      await expect(backendRequest(undefined, `AgentCommand/${encodeURIComponent('a/b')}/update-config`, {})).rejects.toMatchObject({ statusCode: 400 })
      expect(fetchSpy).not.toHaveBeenCalled()
    } finally {
      vi.unstubAllGlobals()
    }
  })
})

describe('proxyToBackendAnonymous', () => {
  it('forwards body, query and signature headers but no caller credentials', async () => {
    // h3 as the BFF resolves it (the tests folder has no node_modules of its own).
    const { createApp, defineEventHandler, toWebHandler } = await import('~~/node_modules/h3')
    const { proxyToBackendAnonymous } = await import('~~/server/utils/backendProxy')
    const seen: { url?: string; headers?: Headers; body?: string } = {}
    vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
      seen.url = String(url)
      seen.headers = new Headers(init.headers as HeadersInit)
      seen.body = init.body == null ? undefined : typeof init.body === 'string' ? init.body : new TextDecoder().decode(init.body as ArrayBuffer)
      return new Response('{"success":true}', { status: 200, headers: { 'content-type': 'application/json' } })
    }))
    try {
      const app = createApp()
      app.use('/hook', defineEventHandler(e => proxyToBackendAnonymous(e, 'v1/integrations/task-trackers/webhooks', 'abc', 'Test')))
      const response = await toWebHandler(app)(new Request('http://bff.local/hook?secret=s3', {
        method: 'POST',
        headers: { cookie: 'better-auth.session_token=t', authorization: 'Bearer t', 'x-organization-id': 'org-a', 'x-hub-signature': 'sha256=ab', 'content-type': 'application/json' },
        body: '{"issue":{"key":"MAINT-7"}}'
      }))
      expect(response.status).toBe(200)
      expect(seen.url).toMatch(/\/api\/v1\/integrations\/task-trackers\/webhooks\/abc\?secret=s3$/)
      expect(seen.headers!.get('cookie')).toBeNull()
      expect(seen.headers!.get('authorization')).toBeNull()
      expect(seen.headers!.get('x-organization-id')).toBeNull()
      expect(seen.headers!.get('x-hub-signature')).toBe('sha256=ab')
      expect(seen.body).toBe('{"issue":{"key":"MAINT-7"}}')
    } finally {
      vi.unstubAllGlobals()
    }
  })
})

describe('proxyToBackend (user session)', () => {
  it('runs as the session only: no cookie jar, client tenant or machine credentials reach the backend', async () => {
    const { createApp, defineEventHandler, toWebHandler } = await import('~~/node_modules/h3')
    const { proxyToBackend } = await import('~~/server/utils/backendProxy')
    getSession.mockResolvedValue({ session: { token: 'tok-1', activeOrganizationId: 'org-1' }, user: { id: 'u-1' } })
    let seen: Headers | undefined
    let target = ''
    vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
      target = String(url)
      seen = new Headers(init.headers as HeadersInit)
      return new Response('{}', { status: 200, headers: { 'content-type': 'application/json' } })
    }))
    try {
      const app = createApp()
      app.use('/api/proxy', defineEventHandler(e => proxyToBackend(e, 'v1', 'tickets/machine-raised', 'Test')))
      const response = await toWebHandler(app)(new Request('http://bff.local/api/proxy/v1/tickets/machine-raised', {
        method: 'POST',
        headers: {
          cookie: 'better-auth.session_token=tok-1.sig; other=x',
          authorization: 'Bearer something-else',
          'x-organization-id': 'org-evil',
          'x-heimdall-agent-key': 'agent-key',
          'x-heimdall-machine-identifier': 'IPC-7',
          'x-heimdall-service-key': 'service-key',
          'x-api-key': 'hmd_auto_abc',
          'x-extension-key': 'hmd_auto_abc',
          'content-type': 'application/json'
        },
        body: '{"stationId":"S-1"}'
      }))
      expect(response.status).toBe(200)
      expect(target).toMatch(/\/api\/v1\/tickets\/machine-raised$/)
      expect(seen!.get('authorization')).toBe('Bearer tok-1')
      // No tenant header: the backend takes the organisation from the session the bearer names.
      expect(seen!.get('x-organization-id')).toBeNull()
      for (const header of ['cookie', 'x-heimdall-agent-key', 'x-heimdall-machine-identifier', 'x-heimdall-service-key', 'x-api-key', 'x-extension-key']) {
        expect(seen!.get(header), header).toBeNull()
      }
      expect(seen!.get('content-type')).toBe('application/json')
    } finally {
      vi.unstubAllGlobals()
      getSession.mockReset()
    }
  })
})
