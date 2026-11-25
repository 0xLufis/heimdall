import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Every `/api/**` route needs a signed-in caller unless it is a listed public route (kiosk, probes,
// Better-Auth, API-key automation, dev bootstrap).
const state = vi.hoisted(() => ({ betterAuthUser: null as any }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.betterAuthUser ? { user: state.betterAuthUser } : null)) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import apiAuth, { isPublicApiPath, PUBLIC_API_ROUTES } from '~~/server/middleware/03.apiAuth'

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

describe('API session guard (deny by default)', () => {
  it('lists every public route with a reason', () => {
    for (const r of PUBLIC_API_ROUTES) expect(r.reason.length, r.prefix).toBeGreaterThan(10)
  })

  it('treats only the listed routes as public', () => {
    for (const p of ['/api/auth/get-session', '/api/auth/sso/status', '/api/health', '/api/ready/', '/api/terminal/ticket', '/api/terminal/machine/1', '/API/Terminal/x', '/api/v1/automation/security-groups/mappings', '/api/ad-mock/ous', '/api/v1/certificatemanagement/crl', '/api/v1/certificatemanagement/ocsp', '/api/v1/certificatemanagement/ocsp/MEow',
      // The backend's API on the web origin: the pass-through adds no credentials, the backend authenticates it.
      '/api/v1', '/api/v1/templates', '/api/v1/tickets/x', '/API/V1/Machine']) {
      expect(isPublicApiPath(p), p).toBe(true)
    }
    for (const p of ['/api/tickets', '/api/healthz', '/api/health/x', '/api/dev/seed-admin', '/api/terminalx', '/api/authx', '/api/v1x', '/api/v10/tickets', '/api/analytics/audit-logs', '/api//terminal/x']) {
      expect(isPublicApiPath(p), p).toBe(false)
    }
  })

  it('answers 401 to anonymous callers on every other API route', async () => {
    for (const p of [
      '/api/tickets', '/api/tickets/x/reserve', '/api/tickets/templates',
      '/api/analytics/audit-logs', '/api/inventory/parts', '/api/skills/catalog', '/api/system/mfa-policy',
      '/api/user/copia-key', '/api/telemetry/config', '/api/integrations/teams/ooo', '/api/infra/alerts/evaluate',
      '/api/terminal/../tickets'
    ]) {
      await expect((apiAuth as any)(event(p)), p).rejects.toMatchObject({ statusCode: 401 })
    }
  })

  it('lets signed-in callers through and caches the user for the route', async () => {
    state.betterAuthUser = { id: 'u-1', name: 'Tech', email: 'u-1@factory.test', role: 'technician' }
    const e = event('/api/tickets/x', true)
    await expect((apiAuth as any)(e)).resolves.toBeUndefined()
    expect(e.context.auth.user.id).toBe('u-1')
  })

  it('does not touch public routes or non-API paths', async () => {
    for (const p of ['/api/terminal/ticket', '/api/terminal/machine/abc', '/api/health', '/dashboard/tickets', '/hubs/maintenance/negotiate']) {
      await expect((apiAuth as any)(event(p)), p).resolves.toBeUndefined()
    }
  })
})
