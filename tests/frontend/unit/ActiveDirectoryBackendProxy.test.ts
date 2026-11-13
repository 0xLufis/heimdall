import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * OU approval used to write a Nitro-memory map (and provision the approver as `it_admin`), while
 * the backend's AD import checked its own `ad_ou_governances` table. The `/api/activedirectory/*`
 * routes now go to the backend, which records the caller as approver and enforces ItAdministration.
 */
const state = vi.hoisted(() => ({ user: null as any, proxied: [] as Array<{ prefix: string; path: string | undefined }>, provisioned: [] as any[] }))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.user ? { user: state.user } : null)) } }
}))
vi.mock('~~/server/utils/backendProxy', async (importOriginal) => ({
  ...(await importOriginal<any>()),
  proxyToBackend: vi.fn(async (_event: any, prefix: string, path: string | undefined) => {
    state.proxied.push({ prefix, path })
    return { proxied: true }
  })
}))
vi.mock('~~/server/utils/authProfiles', async (importOriginal) => ({
  ...(await importOriginal<any>()),
  ensureBetterAuthProfile: vi.fn(async (...args: any[]) => { state.provisioned.push(args) })
}))

import ousHandler from '~~/server/api/activedirectory/ous.get'
import approveHandler from '~~/server/api/activedirectory/ous/approve.post'
import previewHandler from '~~/server/api/activedirectory/preview-import.post'
import importHandler from '~~/server/api/activedirectory/import-hosts.post'

const ORIGINAL_ENV = { ...process.env }

function event(withSession: boolean) {
  const headers: Record<string, string> = withSession ? { cookie: 'better-auth.session_token=t.sig' } : {}
  return { context: {}, method: 'POST', headers: new Headers(headers), node: { req: { headers, method: 'POST' }, res: {} }, path: '/', _requestBody: { ouPath: 'OU=X', approvedBy: 'usr-new-approver' } } as any
}

beforeEach(() => {
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.NODE_ENV = 'development'
  state.user = null
  state.proxied = []
  state.provisioned = []
})

afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
})

describe('/api/activedirectory/* goes to the backend', () => {
  const routes: Array<[string, (e: any) => Promise<any>]> = [
    ['ous', ousHandler as any],
    ['ous/approve', approveHandler as any],
    ['preview-import', previewHandler as any],
    ['import-hosts', importHandler as any]
  ]

  it('answers 401 to anonymous callers and never reaches the backend', async () => {
    for (const [, handler] of routes) {
      await expect(handler(event(false))).rejects.toMatchObject({ statusCode: 401 })
    }
    expect(state.proxied).toEqual([])
  })

  it('proxies every route to /api/v1/activedirectory with the session and provisions nobody', async () => {
    state.user = { id: 'usr-it-1', name: 'IT', email: 'it@factory.test', role: 'it_admin' }
    for (const [path, handler] of routes) {
      expect(await handler(event(true))).toEqual({ proxied: true })
      expect(state.proxied.at(-1)).toEqual({ prefix: 'v1/activedirectory', path })
    }
    expect(state.provisioned).toEqual([])
  })
})
