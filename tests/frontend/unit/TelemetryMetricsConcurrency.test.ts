// @vitest-environment node
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * User-defined telemetry metrics are a read-change-replace list (review r8 L3 follow-up): the backend sends an `ETag`
 * on GET and refuses a PUT whose `If-Match` is stale with 412 `ConcurrencyConflict`. The BFF route forwards the
 * version to the browser, refuses a change built on a list the user has not seen, and saves with `If-Match`; the
 * composable sends the version it loaded and, on 412, reloads the list and says so (no silent overwrite).
 */
const backend = vi.hoisted(() => ({ list: [] as any[], version: 1, puts: [] as Array<{ ifMatch?: string; body: any[] }>, raceOnPut: false }))
vi.mock('~~/server/utils/backendFetch', async () => {
  const { createError } = await import('h3')
  return {
    backendFetch: vi.fn(async (_event: unknown, path: string, opts: { method?: string; body?: any[]; headers?: Record<string, string>; onResponseHeaders?: (h: Headers) => void } = {}) => {
      if (path !== 'telemetry/user-metrics') throw new Error(`unexpected backend path ${path}`)
      const etag = () => `"v${backend.version}"`
      if (opts.method === 'PUT') {
        backend.puts.push({ ifMatch: opts.headers?.['If-Match'], body: opts.body ?? [] })
        if (backend.raceOnPut) backend.version++ // another editor saved between the BFF's read and its write
        if (opts.headers?.['If-Match'] && opts.headers['If-Match'] !== etag()) {
          throw createError({ statusCode: 412, statusMessage: 'The metric list was changed by someone else since it was read; reload it and apply the change again.', data: { code: 2011, codeName: 'ConcurrencyConflict' } })
        }
        backend.list = opts.body ?? []
        backend.version++
      }
      opts.onResponseHeaders?.(new Headers({ etag: etag() }))
      return backend.list
    })
  }
})
vi.mock('~~/server/utils/authz', () => ({ requirePolicy: vi.fn(async () => ({ id: 'u-1' })) }))

import { createApp, createRouter, toWebHandler } from 'h3'
import metricsRoute from '~~/server/api/telemetry/metrics'
import { METRIC_LIST_CHANGED_MESSAGE, metricChangeErrorMessage, useTelemetryMetrics } from '~/composables/useTelemetryMetrics'

const metric = (key: string) => ({ id: `id-${key}`, key, name: key, unit: '°C', category: 'thermal', sourceType: 'SystemCim', nominalValue: 1, upperTolerance: 2, lowerTolerance: 0 })
let handler: (request: Request) => Promise<Response>

beforeEach(() => {
  backend.list = [metric('existing_metric')]
  backend.version = 1
  backend.puts = []
  backend.raceOnPut = false
  const router = createRouter()
  router.use('/api/telemetry/metrics', metricsRoute)
  handler = toWebHandler(createApp().use(router))
})
afterEach(() => vi.unstubAllGlobals())

const post = (body: unknown, ifMatch?: string) => handler(new Request('http://bff.test/api/telemetry/metrics', {
  method: 'POST',
  headers: { 'content-type': 'application/json', ...(ifMatch ? { 'if-match': ifMatch } : {}) },
  body: JSON.stringify(body)
}))

describe('BFF /api/telemetry/metrics: optimistic concurrency', () => {
  it('passes the list version on with the GET', async () => {
    const res = await handler(new Request('http://bff.test/api/telemetry/metrics'))
    expect(res.status).toBe(200)
    expect(res.headers.get('etag')).toBe('"v1"')
  })

  it('saves with If-Match of the version it read, and answers the new version', async () => {
    const res = await post({ key: 'new_metric', name: 'New', unit: 'bar' }, '"v1"')
    expect(res.status).toBe(200)
    expect(backend.puts).toHaveLength(1)
    expect(backend.puts[0]!.ifMatch).toBe('"v1"')
    expect(backend.puts[0]!.body.map((m: any) => m.key)).toEqual(['existing_metric', 'new_metric'])
    expect(res.headers.get('etag')).toBe('"v2"')
  })

  it('refuses a change built on a list the user has not seen with 412, without writing', async () => {
    backend.version = 3 // someone saved after the browser loaded v1
    const res = await post({ key: 'new_metric', name: 'New', unit: 'bar' }, '"v1"')
    expect(res.status).toBe(412)
    expect(backend.puts).toHaveLength(0)
    const del = await handler(new Request('http://bff.test/api/telemetry/metrics?key=existing_metric', { method: 'DELETE', headers: { 'if-match': '"v1"' } }))
    expect(del.status).toBe(412)
    expect(backend.puts).toHaveLength(0)
  })

  it('relays the backend\'s 412 when another save lands between its read and its write', async () => {
    backend.raceOnPut = true
    const res = await post({ key: 'new_metric', name: 'New', unit: 'bar' }, '"v1"')
    expect(res.status).toBe(412)
    expect(backend.list.map((m: any) => m.key)).toEqual(['existing_metric'])
  })
})

describe('useTelemetryMetrics: the version goes along, a 412 reloads the list', () => {
  it('sends If-Match with the loaded version and, on 412, reloads and says the list changed', async () => {
    const calls: Array<{ method: string; ifMatch?: string }> = []
    let conflict = true
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: { method?: string; headers?: Record<string, string>; onResponse?: (ctx: { response: Response }) => void } = {}) => {
      const method = opts.method ?? 'GET'
      calls.push({ method, ifMatch: opts.headers?.['If-Match'] })
      if (method === 'POST' && conflict) {
        throw Object.assign(new Error('412'), { statusCode: 412, data: { statusMessage: 'changed' } })
      }
      opts.onResponse?.({ response: new Response(null, { status: 200, headers: { etag: method === 'GET' ? '"v7"' : '"v8"' } }) })
      return method === 'GET' ? [metric('existing_metric')] : { success: true, metric: metric('new_metric') }
    }))
    const { fetchMetrics, createCustomMetric } = useTelemetryMetrics()
    await fetchMetrics()

    const caught = await createCustomMetric({ key: 'new_metric', name: 'New', unit: 'bar', category: 'thermal' } as any).catch(e => e)
    expect(calls.map(c => c.method)).toEqual(['GET', 'POST', 'GET'])
    expect(calls[1]!.ifMatch).toBe('"v7"')
    expect(metricChangeErrorMessage(caught, 'The metric was not saved.')).toBe(METRIC_LIST_CHANGED_MESSAGE)

    conflict = false
    await createCustomMetric({ key: 'new_metric', name: 'New', unit: 'bar', category: 'thermal' } as any)
    expect(calls[3]).toEqual({ method: 'POST', ifMatch: '"v7"' })
    // The saved list's version is used for the next change.
    await createCustomMetric({ key: 'other_metric', name: 'Other', unit: 'bar', category: 'thermal' } as any)
    expect(calls[4]).toEqual({ method: 'POST', ifMatch: '"v8"' })
  })
})
