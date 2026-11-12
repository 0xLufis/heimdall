import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// `/api/tickets/**` needs a signed-in caller; `/api/terminal/*` (the kiosk) is left alone.
const state = vi.hoisted(() => ({ betterAuthUser: null as any }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.betterAuthUser ? { user: state.betterAuthUser } : null)) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import ticketAuth, { isTicketApiPath } from '~~/server/middleware/03.ticketAuth'

const ORIGINAL_ENV = { ...process.env }

function event(path: string, withSession = false) {
  const headers: Record<string, string> = withSession ? { cookie: 'better-auth.session_token=real-token.signature', host: 'localhost' } : { host: 'localhost' }
  return { context: {}, method: 'GET', headers: new Headers(headers), node: { req: { headers, method: 'GET', url: path }, res: {} }, path } as any
}

beforeEach(() => {
  state.betterAuthUser = null
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.NODE_ENV = 'development'
})
afterEach(() => { process.env = { ...ORIGINAL_ENV } })

describe('ticket route session guard', () => {
  it('matches the ticket routes only', () => {
    for (const p of ['/api/tickets', '/api/tickets/', '/api/tickets/abc', '/api/tickets/abc/comments', '/API/Tickets/x', '/api/tickets/templates/export-tcdut']) {
      expect(isTicketApiPath(p)).toBe(true)
    }
    for (const p of ['/api/terminal/ticket', '/api/terminal/machine/1', '/api/ticketsx', '/api/machines', '/dashboard/tickets']) {
      expect(isTicketApiPath(p)).toBe(false)
    }
  })

  it('answers 401 to anonymous callers on ticket routes', async () => {
    for (const p of ['/api/tickets', '/api/tickets/11111111-1111-1111-1111-111111111111', '/api/tickets/x/reserve', '/api/tickets/settings']) {
      await expect((ticketAuth as any)(event(p))).rejects.toMatchObject({ statusCode: 401 })
    }
  })

  it('lets signed-in callers through', async () => {
    state.betterAuthUser = { id: 'u-1', name: 'Tech', email: 'u-1@factory.test', role: 'technician' }
    await expect((ticketAuth as any)(event('/api/tickets/x', true))).resolves.toBeUndefined()
  })

  it('does not touch the kiosk terminal routes', async () => {
    await expect((ticketAuth as any)(event('/api/terminal/ticket'))).resolves.toBeUndefined()
    await expect((ticketAuth as any)(event('/api/terminal/machine/abc'))).resolves.toBeUndefined()
  })
})
