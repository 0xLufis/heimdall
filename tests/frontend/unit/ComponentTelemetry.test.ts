import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Per-component telemetry: BFF pass-through, bindings validation and 3D node matching.
const state = vi.hoisted(() => ({ role: 'engineer' }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: { id: 'u', email: 'u@x', role: state.role }, session: { token: 'tok', activeOrganizationId: 'org-a' } })) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import telemetryGet from '~~/server/api/machines/[id]/component-telemetry/index.get'
import bindingsGet from '~~/server/api/machines/[id]/component-telemetry/bindings.get'
import bindingsPut from '~~/server/api/machines/[id]/component-telemetry/bindings.put'
import { componentTelemetryForNode, formatComponentValue, normalizeComponentTelemetryBindings } from '~/utils/componentTelemetry'

const ID = '80808080-8080-4080-8080-808080808080'
const COMP = '90909090-9090-4090-8090-909090909090'
let calls: Array<{ url: string; opts: any }> = []

function ev(method: string, body?: unknown, id = ID) {
  const headers = { cookie: 'better-auth.session_token=tok.sig', 'content-type': 'application/json' }
  return { method, context: { params: { id } }, headers: new Headers(headers), node: { req: { method, url: '/api/x', headers }, res: {} }, path: '/api/x', _requestBody: body === undefined ? undefined : JSON.stringify(body) } as any
}

beforeEach(() => {
  calls = []
  state.role = 'engineer'
  process.env.BACKEND_API_URL = 'http://backend.test'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => { calls.push({ url, opts }); return opts.method === 'PUT' ? opts.body.bindings : { stationId: ID, components: [] } }))
})
afterEach(() => vi.unstubAllGlobals())

describe('component telemetry BFF routes', () => {
  it('reads values and bindings as the caller', async () => {
    await telemetryGet(ev('GET'))
    await bindingsGet(ev('GET'))
    expect(calls.map(c => c.url)).toEqual([`http://backend.test/api/v1/machine/${ID}/component-telemetry`, `http://backend.test/api/v1/machine/${ID}/component-telemetry/bindings`])
    expect(calls[0].opts.headers).toEqual({ Authorization: 'Bearer tok', 'X-Organization-Id': 'org-a' })
    await expect(telemetryGet(ev('GET', undefined, 'OP20'))).rejects.toMatchObject({ statusCode: 404 })
  })

  it('replaces bindings with a cleaned body, endpoint managers only', async () => {
    const res = await bindingsPut(ev('PUT', { bindings: [{ componentId: COMP, metric: ' temperature_c ', label: 'Motor', unit: '°C' }, { componentId: COMP, metric: 'temperature_c' }, { componentId: '', metric: '' }] }))
    expect(calls[0].opts).toMatchObject({ method: 'PUT', body: { bindings: [{ componentId: COMP, metric: 'temperature_c', label: 'Motor', unit: '°C' }] } })
    expect(res).toHaveLength(1)
    await expect(bindingsPut(ev('PUT', { bindings: [{ componentId: COMP, metric: 'bad metric!' }] }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(bindingsPut(ev('PUT', {}))).rejects.toMatchObject({ statusCode: 400 })
    state.role = 'technician'
    await expect(bindingsPut(ev('PUT', { bindings: [] }))).rejects.toMatchObject({ statusCode: 403 })
  })
})

describe('component telemetry helpers', () => {
  const telemetry = {
    stationId: ID,
    components: [
      { componentId: COMP, componentName: 'Spindle', functionalSlotIdentifier: '=A1+M1', cadHandle: 'Spindle_Node', deviceTag: '-M1', values: [{ metric: 'temperature_c', unit: '°C', value: 42.137, source: 'live' as const }] }
    ]
  }

  it('matches a 3D node by CAD handle, slot or device tag', () => {
    expect(componentTelemetryForNode(telemetry, 'spindle_node')?.componentId).toBe(COMP)
    expect(componentTelemetryForNode(telemetry, '-m1')?.componentId).toBe(COMP)
    expect(componentTelemetryForNode(telemetry, '=A1+M1')?.componentId).toBe(COMP)
    expect(componentTelemetryForNode(telemetry, 'other')).toBeNull()
    expect(componentTelemetryForNode(null, 'x')).toBeNull()
  })

  it('formats values and validates bindings', () => {
    expect(formatComponentValue({ value: 42.137, unit: '°C' })).toBe('42.1 °C')
    expect(formatComponentValue({ value: 1234.5 })).toBe('1235')
    expect(formatComponentValue({ value: null })).toBe('—')
    expect(normalizeComponentTelemetryBindings([{ componentId: '', metric: 'x' }])).toMatchObject({ ok: false })
    expect(normalizeComponentTelemetryBindings([{ componentId: COMP, metric: 'x'.repeat(65) }])).toMatchObject({ ok: false })
  })
})
