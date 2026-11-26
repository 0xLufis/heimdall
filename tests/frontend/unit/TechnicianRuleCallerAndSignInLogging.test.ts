import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

// The dedication caller comes from the session: enforced by the backend (Security/DedicationGovernance.cs). What
// remains here is the sign-in logging check.
const state = vi.hoisted(() => ({ betterAuthUser: null as any, forwarded: [] as any[] }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.betterAuthUser ? { user: state.betterAuthUser } : null)) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))
vi.mock('~~/server/utils/backendFetch', () => ({
  backendFetch: async (_event: unknown, path: string, opts: any) => {
    state.forwarded.push({ path, ...opts })
    return { id: 'rule-1', ...opts.body }
  }
}))


const ORIGINAL_ENV = { ...process.env }

function event(body: Record<string, unknown>, withSession = true) {
  const headers: Record<string, string> = withSession ? { cookie: 'better-auth.session_token=real-token.signature', 'content-type': 'application/json' } : { 'content-type': 'application/json' }
  return {
    context: { params: {} },
    method: 'POST',
    headers: new Headers(headers),
    node: { req: { headers, method: 'POST', url: '/api/technicians/rules' }, res: {} },
    path: '/api/technicians/rules',
    _requestBody: JSON.stringify(body)
  } as any
}

beforeEach(() => {
  state.betterAuthUser = null
  state.forwarded = []
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.NODE_ENV = 'development'
})
afterEach(() => { process.env = { ...ORIGINAL_ENV } })

describe('SignIn.vue does not log credentials or the sign-in response', () => {
  it('has no console.log of the response or the e-mail', () => {
    const src = readFileSync(resolve(__dirname, '../../../src/frontend/web/app/components/auth/SignIn.vue'), 'utf8')
    expect(src).not.toMatch(/console\.log\([^)]*Response/)
    expect(src).not.toMatch(/console\.(log|info|debug)\([^)]*(email|password|res\b)/)
  })
})
