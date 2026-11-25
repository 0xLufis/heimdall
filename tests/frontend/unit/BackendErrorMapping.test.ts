// @vitest-environment node
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { createServer, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'

// One error mapping for every BFF -> backend call (review ssr-bff 4.3): backendFetch, the automation forwarder
// and the streaming proxies all throw an h3 error with the backend's status and message, 504 on a timeout and 502
// when the backend is unreachable; the app reads that and ASP.NET ProblemDetails alike.
const state = vi.hoisted(() => ({ session: null as any }))
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => state.session) } } }))

import { createApp, createRouter, defineEventHandler, toNodeListener } from 'h3'
import { backendError } from '~~/server/utils/backendError'
import { proxyToBackend } from '~~/server/utils/backendProxy'
import { automationBackendFetch } from '~~/server/utils/securityGroupBackend'
import { fetchErrorMessage, problemDetailsMessage, backendErrorMessage } from '~/utils/fetchError'

const ORIGINAL_ENV = { ...process.env }

describe('backendError', () => {
  beforeEach(() => { vi.spyOn(console, 'warn').mockImplementation(() => {}) })
  afterEach(() => { vi.restoreAllMocks() })

  it('keeps a backend 4xx with its message and body', () => {
    const problem = { title: 'Forbidden', status: 403, detail: 'Needs SystemAdministration.' }
    const err = backendError({ response: { status: 403 }, data: problem }, { what: 'test' })
    expect(err).toMatchObject({ statusCode: 403, statusMessage: 'Needs SystemAdministration.', data: problem })
  })

  it('reads ApiError bodies too', () => {
    expect(backendError({ statusCode: 409, data: { message: 'Already reserved.' } }, { what: 'test' })).toMatchObject({ statusCode: 409, statusMessage: 'Already reserved.' })
  })

  it('maps a timeout to 504 and a 5xx or no answer to 502 with the route\'s message', () => {
    expect(backendError({ name: 'TimeoutError' }, { what: 'test', timeoutMs: 8000 })).toMatchObject({ statusCode: 504, statusMessage: 'The Heimdall backend did not answer within 8 s.' })
    expect(backendError({ response: { status: 500 }, data: { message: 'NullReference' } }, { what: 'test', unavailableMessage: 'Not saved.' })).toMatchObject({ statusCode: 502, statusMessage: 'Not saved.' })
    expect(backendError(new Error('ECONNREFUSED'), { what: 'test' })).toMatchObject({ statusCode: 502, statusMessage: 'The Heimdall backend is currently unavailable.' })
  })

  it('passes the backend\'s deliberate 503 (a feature not configured) on with its message', () => {
    expect(backendError({ response: { status: 503 }, data: { message: 'No command-signing key is configured.' } }, { what: 'test' }))
      .toMatchObject({ statusCode: 503, statusMessage: 'No command-signing key is configured.' })
  })
})

describe('the app reads both error shapes', () => {
  it('reads a BFF error (h3 createError data)', () => {
    expect(fetchErrorMessage({ statusCode: 409, statusMessage: 'Conflict', data: { statusCode: 409, statusMessage: 'Ticket already reserved.' } }, 'x')).toBe('Ticket already reserved.')
  })

  it('reads an ASP.NET ProblemDetails body', () => {
    expect(fetchErrorMessage({ statusCode: 403, statusMessage: 'Forbidden', data: { title: 'Forbidden', status: 403, detail: 'Not your organisation.' } }, 'x')).toBe('Not your organisation.')
    const validation = { title: 'One or more validation errors occurred.', status: 400, errors: { Name: ['The Name field is required.'] } }
    expect(fetchErrorMessage({ statusCode: 400, statusMessage: 'Bad Request', data: validation }, 'x')).toBe('One or more validation errors occurred. The Name field is required.')
    expect(problemDetailsMessage({ title: 'Not Found' })).toBe('Not Found')
    expect(problemDetailsMessage({ unrelated: true })).toBeUndefined()
    expect(backendErrorMessage(validation, 'x')).toBe('One or more validation errors occurred. The Name field is required.')
  })
})

describe('the proxies throw like backendFetch', () => {
  let bff: Server
  let port = 0

  async function listen(server: Server): Promise<number> {
    await new Promise<void>(r => server.listen(0, '127.0.0.1', () => r()))
    return (server.address() as AddressInfo).port
  }

  beforeEach(async () => {
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    state.session = { session: { token: 'tok-1', activeOrganizationId: 'org-1' }, user: { id: 'u-1', role: 'engineer' } }
    // Nothing listens there: the backend is unreachable.
    const closed = createServer()
    const closedPort = await listen(closed)
    await new Promise(r => closed.close(() => r(null)))
    process.env.BACKEND_API_URL = `http://127.0.0.1:${closedPort}`
    const router = createRouter()
    router.use('/api/proxy/**:path', defineEventHandler(e => proxyToBackend(e, 'v1', e.context.params?.path, 'Test')))
    const app = createApp()
    app.use(router)
    bff = createServer(toNodeListener(app))
    port = await listen(bff)
  })

  afterEach(async () => {
    process.env = { ...ORIGINAL_ENV }
    vi.restoreAllMocks()
    bff.closeAllConnections()
    await new Promise(r => bff.close(() => r(null)))
  })

  it('answers an unreachable backend with a thrown 502 (an h3 error body), not a returned one', async () => {
    const res = await fetch(`http://127.0.0.1:${port}/api/proxy/tickets`, { method: 'POST', headers: { cookie: 'better-auth.session_token=tok-1.sig' } })
    expect(res.status).toBe(502)
    const body = await res.json() as { statusMessage?: string; error?: unknown }
    expect(body.statusMessage).toBe('The Heimdall backend is currently unavailable.')
  })

  it('refuses an escaping path with a thrown 400', async () => {
    const res = await fetch(`http://127.0.0.1:${port}/api/proxy/..%2F..%2Fadmin`, { headers: { cookie: 'better-auth.session_token=tok-1.sig' } })
    expect(res.status).toBe(400)
  })

  it('maps the automation forwarder\'s failures the same way', async () => {
    const event = { method: 'GET', path: '/x', context: {}, headers: new Headers({ 'x-api-key': 'k' }), node: { req: { headers: { 'x-api-key': 'k' }, url: '/x' }, res: { setHeader: () => {} } } } as any
    await expect(automationBackendFetch(event, 'mappings')).rejects.toMatchObject({ statusCode: 502, statusMessage: 'The Heimdall backend is currently unavailable.' })
  })
})
