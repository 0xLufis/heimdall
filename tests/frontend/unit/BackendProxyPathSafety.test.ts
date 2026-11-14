import { describe, it, expect, vi } from 'vitest'

// backendProxy imports the Better-Auth instance; the sanitizer under test is pure.
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn() } } }))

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
