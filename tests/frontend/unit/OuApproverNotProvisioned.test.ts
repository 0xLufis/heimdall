import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// OU approval: the approver is the session user, and no account is provisioned for it (it used to
// create a Better-Auth account with the it_admin role for any approver name in the request).
const state = vi.hoisted(() => ({ user: null as any, body: {} as any, provisioned: [] as any[] }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.user ? { user: state.user } : null)) } }
}))
vi.mock('~~/server/utils/authProfiles', async (importOriginal) => ({
  ...(await importOriginal<any>()),
  ensureBetterAuthProfile: vi.fn(async (...args: any[]) => { state.provisioned.push(args) })
}))

import approveHandler from '~~/server/api/activedirectory/ous/approve.post'

const ORIGINAL_ENV = { ...process.env }

function event() {
  const headers = { cookie: 'better-auth.session_token=t.sig' }
  return { context: {}, method: 'POST', headers: new Headers(headers), node: { req: { headers, method: 'POST' }, res: {} }, path: '/', _requestBody: state.body } as any
}

beforeEach(() => {
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.NODE_ENV = 'development'
  state.provisioned = []
})

afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
})

describe('OU approval approver', () => {
  it('records the session user, ignores a body approver and provisions nobody', async () => {
    state.user = { id: 'usr-it-1', name: 'IT', email: 'it@factory.test', role: 'it_admin' }
    state.body = { ouPath: 'OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp', accessLevel: 'read_only', approvedBy: 'usr-new-approver' }
    const res: any = await approveHandler(event())
    expect(res.governance.approvedBy).toBe('usr-it-1')
    expect(state.provisioned).toEqual([])
  })

  it('refuses callers outside IT administration', async () => {
    state.user = { id: 'usr-eng', name: 'Eng', email: 'eng@factory.test', role: 'engineering_admin' }
    state.body = { ouPath: 'OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp' }
    await expect(approveHandler(event())).rejects.toMatchObject({ statusCode: 403 })
  })
})
