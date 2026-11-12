import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

// POST /api/technicians/rules: the dedication caller comes from the session, never from callerRole.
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

import createRuleHandler from '~~/server/api/technicians/rules/index.post'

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

describe('technician rule creation: caller from the session', () => {
  it('answers 401 without a session', async () => {
    await expect(createRuleHandler(event({ technicianName: 'X', targetId: 'T', scopeType: 'machine' }, false))).rejects.toMatchObject({ statusCode: 401 })
    expect(state.forwarded).toHaveLength(0)
  })

  it('ignores a client callerRole: an engineer cannot dedicate somebody else by claiming system_admin', async () => {
    state.betterAuthUser = { id: 'usr-eng', name: 'Engineer Sally', role: 'engineer' }
    await expect(createRuleHandler(event({
      technicianName: 'István Kovács',
      targetId: 'STATION-01',
      scopeType: 'machine',
      callerRole: 'system_admin',
      callerUserName: 'István Kovács',
      assignedByRole: 'system_admin'
    }))).rejects.toMatchObject({ statusCode: 403 })
    expect(state.forwarded).toHaveLength(0)
  })

  it('forwards the rule without any client-chosen caller fields', async () => {
    state.betterAuthUser = { id: 'usr-eng', name: 'Engineer Sally', role: 'engineer' }
    await createRuleHandler(event({
      technicianName: 'Engineer Sally',
      targetId: 'Milling',
      scopeType: 'technology',
      callerRole: 'system_admin',
      assignedByRole: 'system_admin',
      assignedByUserId: 'usr-someone',
      callerUserId: 'usr-someone',
      callerUserName: 'Someone'
    }))
    expect(state.forwarded).toHaveLength(1)
    const body = state.forwarded[0].body
    expect(body.technicianName).toBe('Engineer Sally')
    for (const field of ['callerRole', 'callerUserName', 'callerUserId', 'assignedByRole', 'assignedByUserId', 'assignedByUserName']) {
      expect(body, field).not.toHaveProperty(field)
    }
  })

  it('lets a manager dedicate anyone', async () => {
    state.betterAuthUser = { id: 'usr-mgr', name: 'Plant Manager', role: 'manager' }
    await createRuleHandler(event({ technicianName: 'István Kovács', targetId: 'Milling', scopeType: 'technology' }))
    expect(state.forwarded).toHaveLength(1)
  })
})

describe('SignIn.vue does not log credentials or the sign-in response', () => {
  it('has no console.log of the response or the e-mail', () => {
    const src = readFileSync(resolve(__dirname, '../../../src/frontend/web/app/components/auth/SignIn.vue'), 'utf8')
    expect(src).not.toMatch(/console\.log\([^)]*Response/)
    expect(src).not.toMatch(/console\.(log|info|debug)\([^)]*(email|password|res\b)/)
  })
})
