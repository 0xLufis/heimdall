// @vitest-environment node
import { describe, expect, it } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { runInNewContext } from 'node:vm'

/**
 * Security review r10 D-2: `public/sw.js` stored every `GET /api/*` answer (`get-session`, `/api/v1` data) by URL and
 * served Identity Studio's API (`/admin/studio/api/sessions`: every session token) cache-first forever, so the next
 * person at a shared browser read the previous user's data. The worker now leaves every credential-bearing request to
 * the network and caches only same-origin static files.
 */
const SOURCE = readFileSync(resolve(__dirname, '../../../src/frontend/web/public/sw.js'), 'utf8')
const ORIGIN = 'https://heimdall.plant.example'

function loadWorker(cacheNames: string[] = []) {
  const handlers: Record<string, (event: any) => void> = {}
  const puts: string[] = []
  const deleted: string[] = []
  const names = new Set(cacheNames)
  const cache = {
    put: async (request: any) => { puts.push(typeof request === 'string' ? request : request.url) },
    addAll: async () => {}
  }
  const caches = {
    open: async (name: string) => { names.add(name); return cache },
    match: async () => undefined,
    keys: async () => [...names],
    delete: async (name: string) => { deleted.push(name); names.delete(name); return true }
  }
  const fetch = async () => new Response('{"user":{"id":"a"},"session":{"token":"secret"}}', { status: 200 })
  const self = {
    location: { origin: ORIGIN },
    addEventListener: (type: string, handler: (event: any) => void) => { handlers[type] = handler },
    skipWaiting: () => {},
    clients: { claim: async () => {}, matchAll: async () => [] }
  }
  runInNewContext(SOURCE, { self, caches, fetch, URL, Response, console, Promise })

  async function request(path: string, init: { method?: string, mode?: string } = {}) {
    let responded: Promise<Response> | undefined
    const url = path.startsWith('http') ? path : `${ORIGIN}${path}`
    handlers.fetch!({
      request: { url, method: init.method ?? 'GET', mode: init.mode ?? 'cors' },
      respondWith: (p: Promise<Response>) => { responded = p }
    })
    if (responded) await responded
    await new Promise(r => setTimeout(r, 0))
    return { handled: responded !== undefined }
  }

  async function activate() {
    let done: Promise<unknown> | undefined
    handlers.activate!({ waitUntil: (p: Promise<unknown>) => { done = p } })
    await done
  }

  return { request, activate, puts, deleted, source: SOURCE }
}

describe('service worker: no authenticated answer is cached (r10 D-2)', () => {
  it.each([
    '/api/auth/get-session',
    '/api/v1/tickets',
    '/api/tickets/page?status=Open',
    '/api/user/mfa',
    '/api/invitations/abc',
    '/admin/studio/api/sessions',
    '/admin/studio/api/users/all',
    '/admin/studio',
    '/hubs/maintenance/negotiate'
  ])('leaves GET %s to the network and stores nothing', async (path) => {
    const sw = loadWorker()
    const result = await sw.request(path)
    expect(result.handled).toBe(false)
    expect(sw.puts).toEqual([])
  })

  it('does not store a navigation that carries a query string (a kiosk workstation token)', async () => {
    const sw = loadWorker()
    await sw.request('/terminal/machine/m-1?token=workstation-secret', { mode: 'navigate' })
    expect(sw.puts).toEqual([])
  })

  it('does not handle other origins or non-GET requests', async () => {
    const sw = loadWorker()
    expect((await sw.request('https://other.example/icons/x.png')).handled).toBe(false)
    expect((await sw.request('/icons/icon-192x192.png', { method: 'POST' })).handled).toBe(false)
    expect(sw.puts).toEqual([])
  })

  it('still caches same-origin static files and the plain app shell', async () => {
    const sw = loadWorker()
    await sw.request('/icons/icon-192x192.png')
    await sw.request('/dashboard', { mode: 'navigate' })
    expect(sw.puts).toEqual([`${ORIGIN}/icons/icon-192x192.png`, `${ORIGIN}/dashboard`])
  })

  it('drops the caches of earlier versions on activation (v2 held authenticated answers)', async () => {
    const sw = loadWorker(['heimdall-maintenance-v2'])
    await sw.activate()
    expect(sw.deleted).toContain('heimdall-maintenance-v2')
    expect(sw.source).not.toMatch(/CACHE_NAME = 'heimdall-maintenance-v2'/)
  })
})
