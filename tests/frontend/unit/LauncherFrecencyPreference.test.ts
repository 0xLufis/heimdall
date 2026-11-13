import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

const state = vi.hoisted(() => ({ user: null as any, prefs: new Map<string, unknown>() }))
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => (state.user ? { user: state.user, session: { token: 'tok', activeOrganizationId: 'org-a' } } : null)) } } }))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))
vi.mock('~~/server/utils/userPreferencesStore', () => ({
  readUserPreference: vi.fn(async (userId: string, key: string) => state.prefs.get(`${userId}:${key}`) ?? null),
  writeUserPreference: vi.fn(async (userId: string, key: string, value: unknown) => { state.prefs.set(`${userId}:${key}`, value) })
}))

import frecencyGet from '~~/server/api/user/preferences/launcher-frecency.get'
import frecencyPut from '~~/server/api/user/preferences/launcher-frecency.put'
import { useLauncherFrecency } from '~/composables/useLauncherFrecency'

const ORIGINAL_ENV = { ...process.env }

function as(role: string | null, body?: unknown) {
  state.user = role ? { id: 'u-1', email: 'u@x', role } : null
  const headers = { cookie: 'better-auth.session_token=tok.sig' }
  return { method: 'PUT', context: { params: {} }, headers: new Headers(headers), node: { req: { method: 'PUT', url: '/api/x', headers }, res: {} }, path: '/api/x', _requestBody: body === undefined ? undefined : JSON.stringify(body) } as any
}

beforeEach(() => {
  state.prefs.clear()
  delete process.env.HEIMDALL_ENABLE_DEV
  delete process.env.VITEST
  process.env.NODE_ENV = 'development'
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
  vi.useRealTimers()
})

describe('launcher frecency preference (BFF)', () => {
  const now = Date.now()

  it('stores the caller\'s own, validated entries and reads them back', async () => {
    const saved: any = await frecencyPut(as('technician', { entries: [
      { key: 'ticket:1', title: 'Fault', route: '/dashboard/tickets/1', count: 3, lastUsed: now },
      { key: 'ticket:2', title: 'Phish', route: 'https://evil.example', count: 1, lastUsed: now },
      { key: 'nope', title: 'bad key', count: 1, lastUsed: now }
    ] }))
    expect(saved.entries.map((e: any) => e.key)).toEqual(['ticket:1', 'ticket:2'])
    expect(saved.entries[1].route).toBeUndefined()
    expect(state.prefs.get('u-1:launcher-frecency')).toEqual(saved.entries)
    expect(((await frecencyGet(as('technician'))) as any).entries.map((e: any) => e.key)).toEqual(['ticket:1', 'ticket:2'])
  })

  it('refuses other accounts, anonymous callers and bodies without entries', async () => {
    await expect(frecencyPut(as('technician', { userId: 'someone-else', entries: [] }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(frecencyGet(as(null))).rejects.toMatchObject({ statusCode: 401 })
    await expect(frecencyPut(as('technician', { entries: 'x' }))).rejects.toMatchObject({ statusCode: 400 })
  })
})

describe('useLauncherFrecency', () => {
  it('records picks locally at once and saves them to the server debounced', async () => {
    vi.useFakeTimers()
    const calls: any[] = []
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
      calls.push({ url, opts })
      if (opts.method === 'PUT') return { entries: opts.body.entries }
      return { entries: [{ key: 'page:/dashboard/map', title: 'Plant Map', route: '/dashboard/map', count: 4, lastUsed: Date.now() }] }
    }))
    const store = useLauncherFrecency()
    await store.load()
    expect(store.recent().map(r => r.title)).toEqual(['Plant Map'])
    store.record({ id: 'tickets:t1', providerId: 'tickets', kind: 'ticket', title: 'Fault', icon: 'i-lucide-ticket', score: 0, searchFields: [], frecencyKey: 'ticket:t1', actions: [{ id: 'open', label: 'Open', route: '/dashboard/tickets/t1' }] })
    store.record({ id: 'tickets:t1', providerId: 'tickets', kind: 'ticket', title: 'Fault', icon: 'i-lucide-ticket', score: 0, searchFields: [], frecencyKey: 'ticket:t1', actions: [{ id: 'open', label: 'Open', route: '/dashboard/tickets/t1' }] })
    expect(store.recent('ticket')[0]).toMatchObject({ title: 'Fault', frecencyKey: 'ticket:t1' })
    expect(JSON.parse(localStorage.getItem('heimdall:launcher:frecency')!).find((e: any) => e.key === 'ticket:t1').count).toBe(2)
    expect(calls.filter(c => c.opts.method === 'PUT')).toHaveLength(0)
    await vi.advanceTimersByTimeAsync(2000)
    const puts = calls.filter(c => c.opts.method === 'PUT')
    expect(puts).toHaveLength(1)
    expect(puts[0].url).toBe('/api/user/preferences/launcher-frecency')
    expect(store.boost('page:/dashboard/map')).toBeGreaterThan(0)
  })
})
