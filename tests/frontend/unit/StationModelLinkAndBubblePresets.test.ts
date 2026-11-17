import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

const state = vi.hoisted(() => ({ user: null as any, prefs: new Map<string, unknown>() }))
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => (state.user ? { user: state.user, session: { token: 'tok', activeOrganizationId: 'org-a' } } : null)) } } }))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))
vi.mock('~~/server/utils/userPreferencesStore', () => ({
  readUserPreference: vi.fn(async (userId: string, key: string) => state.prefs.get(`${userId}:${key}`) ?? null),
  writeUserPreference: vi.fn(async (userId: string, key: string, value: unknown) => { state.prefs.set(`${userId}:${key}`, value) })
}))

import modelPut from '~~/server/api/machines/[id]/model-3d.put'
import presetsGet from '~~/server/api/user/preferences/telemetry-bubble-presets.get'
import presetsPut from '~~/server/api/user/preferences/telemetry-bubble-presets.put'
import { validateStationModelUrl, stationModelViewUrl, isStoredStationModelPath } from '~/utils/stationModelUrl'
import { normalizeBubblePresets, matchingPresetId, presetIdFor, BUILT_IN_BUBBLE_PRESETS, MAX_USER_BUBBLE_PRESETS } from '~/utils/telemetryBubblePresets'
import { useTelemetryBubblePresets } from '~/composables/useTelemetryBubblePresets'

const ORIGINAL_ENV = { ...process.env }
const ID = '10101010-1010-1010-1010-101010101010'

function as(role: string | null, body?: unknown, params: Record<string, string> = { id: ID }) {
  state.user = role ? { id: 'u-1', email: 'u@x', role } : null
  const headers = { cookie: 'better-auth.session_token=tok.sig' }
  return { method: 'PUT', context: { params }, headers: new Headers(headers), node: { req: { method: 'PUT', url: '/api/x', headers }, res: {} }, path: '/api/x', _requestBody: body === undefined ? undefined : JSON.stringify(body) } as any
}

beforeEach(() => {
  state.prefs.clear()
  process.env.BACKEND_API_URL = 'http://backend.test'
  delete process.env.HEIMDALL_ENABLE_DEV
  delete process.env.VITEST
  process.env.NODE_ENV = 'development'
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

describe('station 3D model link', () => {
  it('accepts same-origin glTF paths only', () => {
    expect(validateStationModelUrl('  /models/op20.glb ')).toEqual({ ok: true, value: '/models/op20.glb' })
    expect(validateStationModelUrl('https://heimdall.plant/models/a.gltf?v=2', 'https://heimdall.plant')).toEqual({ ok: true, value: '/models/a.gltf?v=2' })
    expect(validateStationModelUrl('')).toEqual({ ok: true, value: null })
    for (const bad of ['https://evil.example/a.glb', '//evil.example/a.glb', 'models/a.glb', '/models/../secret.glb', '/models/a.obj', 'javascript:alert(1)']) {
      expect(validateStationModelUrl(bad, 'https://heimdall.plant').ok, bad).toBe(false)
    }
  })

  it('stores the link through the backend as the caller, endpoint managers only', async () => {
    const calls: any[] = []
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => { calls.push({ url, opts }); return null }))
    await expect(modelPut(as('technician', { model3dUrl: '/m.glb' }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(modelPut(as('engineer', { model3dUrl: 'https://evil/x.glb' }))).rejects.toMatchObject({ statusCode: 400 })
    expect(await modelPut(as('engineer', { model3dUrl: '/models/op20.glb' }))).toEqual({ model3dUrl: '/models/op20.glb' })
    expect(calls[0]).toMatchObject({ url: `http://backend.test/api/v1/machine/${ID}/model-3d`, opts: { method: 'PUT', body: { model3dUrl: '/models/op20.glb' }, headers: { Authorization: 'Bearer tok' } } })
  })

  it('passes the backend\'s refusals on (no 501 fallback any more)', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('nf'), { response: { status: 404 }, data: { code: 'MachineNotFound', message: 'Machine not found.' } }) }))
    await expect(modelPut(as('engineer', { model3dUrl: '/m.glb' }))).rejects.toMatchObject({ statusCode: 404 })
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('nf'), { response: { status: 404 }, data: undefined }) }))
    await expect(modelPut(as('engineer', { model3dUrl: '/m.glb' }))).rejects.toMatchObject({ statusCode: 404 })
  })

  it('accepts and maps an uploaded model\'s stored path to the BFF route', () => {
    expect(validateStationModelUrl(`/api/v1/machine/${ID}/model`)).toEqual({ ok: true, value: `/api/v1/machine/${ID}/model` })
    expect(validateStationModelUrl(`/api/v1/machine/${ID}/model/../x`).ok).toBe(false)
    expect(stationModelViewUrl(`/api/v1/machine/${ID.toUpperCase()}/model`)).toBe(`/api/machines/${ID}/model`)
    expect(stationModelViewUrl('/models/op20.glb')).toBe('/models/op20.glb')
    expect(stationModelViewUrl(null)).toBeNull()
    expect(isStoredStationModelPath(`/api/machines/${ID}/model`)).toBe(true)
    expect(isStoredStationModelPath('/models/op20.glb')).toBe(false)
  })
})

describe('station 3D model upload', () => {
  it('streams a multipart upload to the backend as the caller, endpoint managers only', async () => {
    const proxied: any[] = []
    vi.doMock('~~/server/utils/backendProxy', async (orig) => ({ ...(await orig() as object), proxyToBackend: vi.fn(async (...args: unknown[]) => { proxied.push(args); return { id: 'f', url: `/api/v1/machine/${ID}/model` } }) }))
    vi.resetModules()
    const { default: uploadPut } = await import('~~/server/api/machines/[id]/model.put')
    const { default: modelGet } = await import('~~/server/api/machines/[id]/model.get')
    const ev = (role: string, headers: Record<string, string>, params = { id: ID }) => {
      const e = as(role, undefined, params)
      for (const [k, v] of Object.entries(headers)) { e.headers.set(k, v); e.node.req.headers[k] = v }
      return e
    }
    await expect(uploadPut(ev('technician', { 'content-type': 'multipart/form-data; boundary=x' }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(uploadPut(ev('engineer', { 'content-type': 'application/json' }))).rejects.toMatchObject({ statusCode: 415 })
    await expect(uploadPut(ev('engineer', { 'content-type': 'multipart/form-data; boundary=x', 'content-length': String(60 * 1024 * 1024) }))).rejects.toMatchObject({ statusCode: 413 })
    await expect(uploadPut(ev('engineer', { 'content-type': 'multipart/form-data; boundary=x' }, { id: '../admin' }))).rejects.toMatchObject({ statusCode: 404 })
    await expect(uploadPut(ev('engineer', { 'content-type': 'multipart/form-data; boundary=x' }))).resolves.toMatchObject({ url: `/api/v1/machine/${ID}/model` })
    // The 50 MB limit holds for a chunked upload too: proxyToBackend streams the body and cuts it there.
    expect(proxied[0].slice(1)).toEqual(['v1', `machine/${ID}/model`, 'StationModel', 50 * 1024 * 1024 + 64 * 1024])
    await modelGet(ev('technician', {}))
    expect(proxied[1].slice(1)).toEqual(['v1', `machine/${ID}/model`, 'StationModel'])
    vi.doUnmock('~~/server/utils/backendProxy')
  })

  it('reports no model when the backend has none, but passes an unknown station on', async () => {
    const { default: infoGet } = await import('~~/server/api/machines/[id]/model/info.get')
    vi.stubGlobal('$fetch', vi.fn(async () => ({ id: 'f', fileName: 'op20.glb', sizeBytes: 9, url: `/api/v1/machine/${ID}/model` })))
    expect(await infoGet(as('technician'))).toMatchObject({ model: { fileName: 'op20.glb', url: `/api/machines/${ID}/model` } })
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('nf'), { response: { status: 404 }, data: undefined }) }))
    expect(await infoGet(as('technician'))).toEqual({ model: null })
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('nf'), { response: { status: 404 }, data: { code: 1, message: 'Station not found.' } }) }))
    await expect(infoGet(as('technician'))).rejects.toMatchObject({ statusCode: 404 })
  })
})

describe('telemetry bubble presets', () => {
  it('validates stored presets: ids, names, boolean fields, no built-in ids, at most 20', () => {
    const many = Array.from({ length: 30 }, (_, i) => ({ id: `p-${i}`, name: `P ${i}`, fields: { oee: true } }))
    expect(normalizeBubblePresets(many)).toHaveLength(MAX_USER_BUBBLE_PRESETS)
    expect(normalizeBubblePresets([
      { id: 'Night-Shift', name: '  Night ', fields: { oee: 'yes', sla: true } },
      { id: 'night-shift', name: 'dupe', fields: {} },
      { id: 'builtin-full', name: 'spoof', fields: {} },
      { id: '../x', name: 'bad', fields: {} },
      { id: 'empty', name: '', fields: {} }
    ])).toEqual([{ id: 'night-shift', name: 'Night', fields: { oee: false, yield: false, partsHour: false, sla: true, oscillation: false } }])
    expect(matchingPresetId(BUILT_IN_BUBBLE_PRESETS[1]!.fields, BUILT_IN_BUBBLE_PRESETS)).toBe('builtin-production')
    expect(presetIdFor('Line 2 view!', [{ id: 'line-2-view', name: 'x', fields: BUILT_IN_BUBBLE_PRESETS[0]!.fields }])).toBe('line-2-view-2')
  })

  it('keeps each user\'s presets to themselves', async () => {
    const saved: any = await presetsPut(as('technician', { presets: [{ id: 'mine', name: 'Mine', fields: { sla: true } }] }, {}))
    expect(saved.presets).toHaveLength(1)
    expect(state.prefs.get('u-1:telemetry-bubble-presets')).toEqual(saved.presets)
    await expect(presetsPut(as('technician', { userId: 'someone-else', presets: [] }, {}))).rejects.toMatchObject({ statusCode: 403 })
    await expect(presetsGet(as(null, undefined, {}))).rejects.toMatchObject({ statusCode: 401 })
    expect(((await presetsGet(as('technician', undefined, {}))) as any).presets.map((p: any) => p.id)).toEqual(['mine'])
  })

  it('applies, saves and deletes presets through the BFF', async () => {
    let stored: unknown[] = []
    vi.stubGlobal('$fetch', vi.fn(async (_url: string, opts: any = {}) => {
      if (opts.method === 'PUT') stored = opts.body.presets
      return { presets: stored }
    }))
    const p = useTelemetryBubblePresets()
    await p.load()
    expect(p.activePresetId.value).toBe('builtin-full')
    p.applyPreset('builtin-maintenance')
    expect(p.fields.value).toMatchObject({ yield: false, sla: true })
    p.toggleField('yield')
    expect(p.activePresetId.value).toBeNull()
    expect(await p.saveCurrentAs('My view')).toBe(true)
    expect(p.userPresets.value.map(x => x.id)).toEqual(['my-view'])
    expect(p.activePresetId.value).toBe('my-view')
    await p.deletePreset('my-view')
    expect(p.userPresets.value).toEqual([])
  })

  it('ships an idempotent migration for the preference table', () => {
    const sql = readFileSync(resolve(__dirname, '../../../src/frontend/web/server/database/drizzle/0009_user_preference.sql'), 'utf-8')
    expect(sql).toContain('CREATE TABLE IF NOT EXISTS "auth"."user_preference"')
    expect(sql).toContain('CREATE UNIQUE INDEX IF NOT EXISTS "user_preference_user_key_idx"')
  })
})
