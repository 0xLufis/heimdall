import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// GET /api/terminal/machine/:id must not forward the client's raw headers to the backend.
const state = vi.hoisted(() => ({ betterAuthUser: null as any, session: null as any }))

vi.mock('~~/server/utils/auth', () => ({
  auth: {
    api: {
      getSession: vi.fn(async () => (state.betterAuthUser ? { user: state.betterAuthUser, session: state.session } : null))
    }
  }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import handler from '~~/server/api/terminal/machine/[id].get'
import { machinesStore } from '~~/server/utils/machinesStore'

const ORIGINAL_ENV = { ...process.env }

function event(id: string, headers: Record<string, string>, query = '') {
  return {
    context: { params: { id } },
    method: 'GET',
    headers: new Headers(headers),
    node: { req: { headers, method: 'GET', url: `/api/terminal/machine/${id}${query}` }, res: {} },
    path: `/api/terminal/machine/${id}${query}`
  } as any
}

let fetchCalls: Array<{ url: string; opts: any }> = []

beforeEach(() => {
  state.betterAuthUser = null
  state.session = null
  fetchCalls = []
  process.env.BACKEND_API_URL = 'http://backend.test'
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.NODE_ENV = 'development'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
    fetchCalls.push({ url, opts })
    return { id: 'm-1', name: 'Station', status: 'active', customIdentifier: 'ST-1' }
  }))
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

describe('terminal machine route: backend headers', () => {
  it('forwards only the session bearer and the session organisation for an operator session', async () => {
    state.betterAuthUser = { id: 'op-1', name: 'Operator', role: 'technician' }
    state.session = { token: 'sess-token', activeOrganizationId: 'org-session' }
    const res: any = await handler(event('unknown-station', {
      cookie: 'better-auth.session_token=sess-token.sig; other=1',
      'x-organization-id': 'org-attacker',
      'x-forwarded-for': '10.0.0.1'
    }))
    expect(res.machine.id).toBe('m-1')
    // The machine lookup, then the station's tickets read as the operator (backend tenant filter).
    expect(fetchCalls.map(c => c.url)).toEqual(['http://backend.test/api/v1/machine/unknown-station', 'http://backend.test/api/v1/tickets'])
    for (const call of fetchCalls) expect(call.opts.headers).toEqual({ Authorization: 'Bearer sess-token', 'X-Organization-Id': 'org-session' })
    // A session has no kiosk station view: no snapshot, and certainly no generated one (review terminal-03).
    expect(res.telemetry).toBeNull()
  })

  it('sends no client headers for a workstation-token kiosk, only the service key and its ClientPc', async () => {
    process.env.HEIMDALL_TERMINAL_TOKENS = 'workstation-token-0123456789@pc-1:unknown-station|ST-1|a%2F..%2Fadmin'
    process.env.HEIMDALL_BFF_SERVICE_KEY = 'svc-key-0123456789abcdef0123456789abcdef'
    await handler(event('unknown-station', {
      authorization: 'Bearer workstation-token-0123456789',
      'x-organization-id': 'org-attacker'
    }))
    expect(fetchCalls[0].url).toBe('http://backend.test/api/v1/terminal/stations/unknown-station')
    expect(fetchCalls[0].opts.headers).toEqual({ 'X-Heimdall-Service-Key': 'svc-key-0123456789abcdef0123456789abcdef' })
    expect(fetchCalls[0].opts.query).toEqual({ clientPcId: 'pc-1' })
  })

  it('dev bypass reads a backend-only station without forwarding any client credentials', async () => {
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    const res: any = await handler(event('LINE-01-OP100', {
      cookie: 'better-auth.session_token=stale.sig',
      authorization: 'Bearer not-a-registered-token',
      'x-organization-id': 'org-attacker'
    }))
    expect(res.machine.id).toBe('m-1')
    expect(res.workstation.authenticatedVia).toBe('DevBypass')
    // The station, then its tickets: both without the client's cookie, bearer or tenant header.
    expect(fetchCalls.map(c => c.url)).toEqual(['http://backend.test/api/v1/machine/LINE-01-OP100', 'http://backend.test/api/v1/tickets'])
    for (const call of fetchCalls) expect(call.opts.headers).toEqual({})
  })

  it('the dev demo token reads backend-only stations the same way', async () => {
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    const res: any = await handler(event('LINE-01-OP100', {}, '?token=kiosk-token-op10'))
    expect(res.machine.id).toBe('m-1')
    for (const call of fetchCalls) expect(call.opts.headers).toEqual({})
  })

  it('without dev mode an unauthenticated kiosk gets 401 and the backend is not asked', async () => {
    await expect(handler(event('LINE-01-OP100', {}))).rejects.toMatchObject({ statusCode: 401 })
    expect(fetchCalls).toEqual([])
  })

  it('an operator session looks a station identifier with a space up encoded once (review terminal-21)', async () => {
    state.betterAuthUser = { id: 'op-1', name: 'Operator', role: 'technician' }
    state.session = { token: 'sess-token', activeOrganizationId: 'org-session' }
    await handler(event('LINE%201-OP10', { cookie: 'better-auth.session_token=sess-token.sig' }))
    expect(fetchCalls[0]!.url).toBe('http://backend.test/api/v1/machine/LINE%201-OP10')
  })

  it('looks the session\'s station up once per poll, bounded (review terminal-11)', async () => {
    state.betterAuthUser = { id: 'op-1', name: 'Operator', role: 'technician' }
    state.session = { token: 'sess-token', activeOrganizationId: 'org-session' }
    await handler(event('unknown-station', { cookie: 'better-auth.session_token=sess-token.sig' }))
    expect(fetchCalls[0]!.opts).toMatchObject({ retry: 0, timeout: 8000 })
  })

  it('reads the session\'s and the dev kiosk\'s ticket list bounded and without automatic retry (F1 follow-up)', async () => {
    state.betterAuthUser = { id: 'op-1', name: 'Operator', role: 'technician' }
    state.session = { token: 'sess-token', activeOrganizationId: 'org-session' }
    await handler(event('unknown-station', { cookie: 'better-auth.session_token=sess-token.sig' }))
    const ticketRead = fetchCalls.find(c => c.url === 'http://backend.test/api/v1/tickets')!
    expect(ticketRead.opts).toMatchObject({ retry: 0, timeout: 8000 })

    fetchCalls = []
    state.betterAuthUser = null
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    await handler(event('LINE-01-OP100', {}))
    expect(fetchCalls.find(c => c.url === 'http://backend.test/api/v1/tickets')!.opts).toMatchObject({ retry: 0, timeout: 8000 })
  })

  it('asks the backend for the station\'s tickets only, and still narrows the answer itself (follow-up tickets-station-filter)', async () => {
    state.betterAuthUser = { id: 'op-1', name: 'Operator', role: 'technician' }
    state.session = { token: 'sess-token', activeOrganizationId: 'org-session' }
    const STATION = '3f1c2a9e-0000-4000-8000-0000000000a1'
    let stationId = STATION
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
      fetchCalls.push({ url, opts })
      if (url.endsWith('/api/v1/tickets')) {
        return [
          { id: '6a0e5d1c-0000-4000-8000-000000000001', ticketNumber: 'TKT-1', title: 'Spindle alarm', status: 'Open', priority: 'High', machineId: STATION, createdAt: '2026-11-18T06:00:00Z' },
          // What a backend without the filter would still send: another station's ticket.
          { id: '6a0e5d1c-0000-4000-8000-000000000002', ticketNumber: 'TKT-2', title: 'Conveyor jam', status: 'Open', priority: 'High', machineId: '3f1c2a9e-0000-4000-8000-0000000000b2', createdAt: '2026-11-18T06:01:00Z' }
        ]
      }
      return { id: stationId, name: 'Station', status: 'active', customIdentifier: 'ST-1' }
    }))
    const res: any = await handler(event('ST-1', { cookie: 'better-auth.session_token=sess-token.sig' }))
    const ticketRead = fetchCalls.find(c => c.url === 'http://backend.test/api/v1/tickets')!
    expect(ticketRead.opts.query).toEqual({ stationId: STATION })
    expect(ticketRead.opts).toMatchObject({ retry: 0, timeout: 8000 })
    expect(res.recentTickets.map((t: any) => t.ticketNumber)).toEqual(['TKT-1'])

    // A station without a backend id (the dev fleet) asks without the filter.
    fetchCalls = []
    stationId = 'm-1'
    await handler(event('ST-1', { cookie: 'better-auth.session_token=sess-token.sig' }))
    expect(fetchCalls.find(c => c.url === 'http://backend.test/api/v1/tickets')!.opts.query).toBeUndefined()
  })

  it('a ticket list that does not answer in time leaves the station page standing', async () => {
    state.betterAuthUser = { id: 'op-1', name: 'Operator', role: 'technician' }
    state.session = { token: 'sess-token', activeOrganizationId: 'org-session' }
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
      fetchCalls.push({ url, opts })
      if (url.endsWith('/api/v1/tickets')) throw Object.assign(new Error('<no response> timeout'), { name: 'FetchError' })
      return { id: 'm-1', name: 'Station', status: 'active', customIdentifier: 'ST-1' }
    }))
    const res: any = await handler(event('unknown-station', { cookie: 'better-auth.session_token=sess-token.sig' }))
    expect(res.machine.id).toBe('m-1')
    expect(Array.isArray(res.recentTickets)).toBe(true)
    expect(fetchCalls.filter(c => c.url.endsWith('/api/v1/tickets'))).toHaveLength(1)
  })

  it('encodes the station id in the backend path', async () => {
    process.env.HEIMDALL_TERMINAL_TOKENS = 'workstation-token-0123456789@pc-1:unknown-station|ST-1|a%2F..%2Fadmin'
    await handler(event('a%2F..%2Fadmin', { 'x-terminal-token': 'workstation-token-0123456789' }))
    expect(fetchCalls[0].url).not.toContain('/admin')
  })
})

describe('terminal machine route: the demo fleet never shadows a backend station (review terminal-08)', () => {
  const session = () => {
    state.betterAuthUser = { id: 'op-1', name: 'Operator', role: 'technician' }
    state.session = { token: 'sess-token', activeOrganizationId: 'org-session' }
  }
  afterEach(() => {
    process.env = { ...ORIGINAL_ENV }
    machinesStore.reset()
  })

  it('an operator session gets the backend\'s station for an identifier the demo fleet also has', async () => {
    session()
    vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
      fetchCalls.push({ url, opts })
      return url.includes('/api/v1/machine/') ? { id: '99999999-0000-4000-8000-000000000001', name: 'Real OP10', status: 'active', customIdentifier: 'STATION-OP10-01' } : []
    }))
    const res: any = await handler(event('STATION-OP10-01', { cookie: 'better-auth.session_token=sess-token.sig' }))
    expect(res.machine).toMatchObject({ id: '99999999-0000-4000-8000-000000000001', name: 'Real OP10' })
  })

  it('outside explicit dev mode there is no demo fleet: an unknown station is 404, not a demo machine', async () => {
    delete process.env.VITEST
    delete process.env.HEIMDALL_ENABLE_DEV
    machinesStore.reset()
    session()
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
      if (url.includes('/api/v1/machine/')) throw Object.assign(new Error('404'), { statusCode: 404 })
      return []
    }))
    await expect(handler(event('STATION-OP10-01', { cookie: 'better-auth.session_token=sess-token.sig' }))).rejects.toMatchObject({ statusCode: 404 })
    expect(warn).not.toHaveBeenCalled()
  })

  it('in dev mode the demo station is the fallback when the backend does not know the identifier', async () => {
    session()
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
      if (url.includes('/api/v1/machine/')) throw Object.assign(new Error('404'), { statusCode: 404 })
      return []
    }))
    const res: any = await handler(event('STATION-OP10-01', { cookie: 'better-auth.session_token=sess-token.sig' }))
    expect(res.machine).toMatchObject({ id: '10101010-1010-1010-1010-101010101010', displayName: 'OP-10 CNC Machining Cell' })
  })
})
