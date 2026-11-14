import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// GET /api/tickets/page: the backend pages (TicketPageDto) and the tickets are merged with the BFF
// cache; an older backend that answers the whole array is paged in the BFF with the same contract.
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: { id: 'u-1', name: 'Tess', role: 'technician' }, session: { token: 't', activeOrganizationId: 'org-a' } })) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))
vi.mock('~~/server/utils/authProfiles', () => ({ ensureBetterAuthProfile: vi.fn(async () => undefined) }))

import handler from '~~/server/api/tickets/page.get'
import { pageTickets, parseTicketPageQuery } from '~~/server/utils/ticketPages'
import { resetTicketsStore } from '~~/server/utils/ticketsStore'

const id = (n: number) => `${String(n).padStart(8, '0')}-0000-4000-8000-000000000000`
const raw = (n: number, status: string, minutesAgo: number) => ({
  id: id(n), ticketNumber: `TKT-${n}`, organizationId: 'org-a', title: `Fault ${n}`, status, priority: 'Medium',
  createdAt: new Date(Date.UTC(2026, 10, 13, 12, 0) - minutesAgo * 60000).toISOString()
})

let calls: Array<{ url: string; opts: any }> = []
let answer: (url: string, opts: any) => unknown

function get(query: string) {
  const headers = { cookie: 'better-auth.session_token=t.sig' }
  const url = `/api/tickets/page?${query}`
  return handler({ method: 'GET', context: {}, headers: new Headers(headers), node: { req: { method: 'GET', url, headers }, res: {} }, path: url } as any)
}

beforeEach(() => {
  resetTicketsStore()
  calls = []
  process.env.BACKEND_API_URL = 'http://backend.test'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
    calls.push({ url, opts })
    const res = answer(url, opts)
    if (res instanceof Error) throw res
    return res
  }))
})
afterEach(() => vi.unstubAllGlobals())

describe('ticket pages', () => {
  it('relays the backend page as the caller with the counts per status', async () => {
    answer = () => ({ items: [raw(1, 'Closed', 1)], nextCursor: 'k2', total: 212, countsByStatus: { Closed: 212, Open: 4 } })
    const page: any = await get('status=Closed&limit=25&q=fault')
    expect(calls[0].url).toBe('http://backend.test/api/v1/tickets')
    expect(calls[0].opts.headers.Authorization).toBe('Bearer t')
    expect(calls[0].opts.query).toMatchObject({ status: 'Closed', limit: 25, q: 'fault', sort: 'lifecycle', dir: 'asc' })
    expect(page).toMatchObject({ total: 212, nextCursor: 'k2', countsByStatus: { Closed: 212, Open: 4 }, pagedBy: 'backend' })
    expect(page.items[0]).toMatchObject({ id: id(1), ticketNumber: 'TKT-1', status: 'Closed' })
  })

  it('pages the full list in the BFF when the backend answers an array (older backend)', async () => {
    const all = [raw(1, 'Closed', 5), raw(2, 'Open', 1), raw(3, 'Closed', 2), raw(4, 'Closed', 9)]
    answer = () => all
    const first: any = await get('status=Closed&limit=2')
    expect(first.pagedBy).toBe('bff')
    expect(first.total).toBe(3)
    expect(first.countsByStatus).toEqual({ Closed: 3, Open: 1 })
    // Same rank: newest first.
    expect(first.items.map((t: any) => t.id)).toEqual([id(3), id(1)])
    const second: any = await get(`status=Closed&limit=2&cursor=${first.nextCursor}`)
    expect(second.items.map((t: any) => t.id)).toEqual([id(4)])
    expect(second.nextCursor).toBeNull()
  })

  it('relays refusals and reports an unreachable backend', async () => {
    answer = () => Object.assign(new Error('x'), { statusCode: 400, data: { message: 'The cursor belongs to another sort order; start again without it.' } })
    await expect(get('limit=5&cursor=abc')).rejects.toMatchObject({ statusCode: 400, statusMessage: 'The cursor belongs to another sort order; start again without it.' })
    answer = () => new Error('ECONNREFUSED')
    await expect(get('limit=5')).rejects.toMatchObject({ statusCode: 502 })
  })

  it('BFF paging sorts lifecycle then newest and filters like the backend', () => {
    const tickets: any[] = [
      { id: 'a', status: 'Closed', priority: 'Low', title: 'x', createdAt: '2026-11-13T10:00:00Z' },
      { id: 'b', status: 'Open', priority: 'High', title: 'y', createdAt: '2026-11-13T09:00:00Z' },
      { id: 'c', status: 'Open', priority: 'Low', title: 'z', createdAt: '2026-11-13T11:00:00Z' }
    ]
    expect(pageTickets(tickets, parseTicketPageQuery({}), 0).items.map(t => t.id)).toEqual(['c', 'b', 'a'])
    expect(pageTickets(tickets, parseTicketPageQuery({ sort: 'priority' }), 0).items.map(t => t.id)).toEqual(['b', 'c', 'a'])
    const low = pageTickets(tickets, parseTicketPageQuery({ priority: 'Low', status: 'Open' }), 0)
    expect(low.items.map(t => t.id)).toEqual(['c'])
    expect(low.countsByStatus).toEqual({ Closed: 1, Open: 1 })
  })
})
