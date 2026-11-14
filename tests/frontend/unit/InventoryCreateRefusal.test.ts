import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// POST /api/inventory/parts: a tenant user without an organisation gets the backend's 403 (security
// round 2) with its message; nothing is kept or invented by the BFF.
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: { id: 'u-1', name: 'Tess', role: 'technician' }, session: { token: 't' } })) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import createPart from '~~/server/api/inventory/parts/index.post'

const NO_ORG = "Your account has no organisation; inventory items cannot be created for it."

function post(body: unknown) {
  const headers = { cookie: 'better-auth.session_token=t.sig' }
  return createPart({ method: 'POST', context: {}, headers: new Headers(headers), node: { req: { method: 'POST', url: '/api/inventory/parts', headers }, res: {} }, path: '/api/inventory/parts', _requestBody: JSON.stringify(body) } as any)
}

let posted = 0
beforeEach(() => {
  posted = 0
  process.env.BACKEND_API_URL = 'http://backend.test'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
    if (opts.method === 'POST' && url.endsWith('/api/v1/inventory')) {
      posted++
      throw Object.assign(new Error('forbidden'), { statusCode: 403, response: { status: 403 }, data: { code: 2, codeName: 'AccessDenied', message: NO_ORG } })
    }
    return []
  }))
})
afterEach(() => vi.unstubAllGlobals())

describe('inventory intake refused by the backend', () => {
  it('answers 403 with the backend message', async () => {
    await expect(post({ name: 'Bearing', customIdentifier: 'BRG-1', trackingType: 'serialized' }))
      .rejects.toMatchObject({ statusCode: 403, statusMessage: NO_ORG })
    expect(posted).toBe(1)
  })
})
