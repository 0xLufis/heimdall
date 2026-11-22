import { describe, it, expect, beforeEach, vi } from 'vitest'

// The pending-syncs route reads the backend as the session user.
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: { id: 'usr-engineer-01', name: 'Eng', role: 'engineer' }, session: { token: 'tok' } })) } }
}))
import {
  getUserCopiaKey,
  setUserCopiaKey,
  clearUserCopiaKey,
  maskApiKey
} from '~~/server/utils/copiaUserKeyStore'
import copiaKeyGetHandler from '~~/server/api/user/copia-key.get'
import copiaKeyPostHandler from '~~/server/api/user/copia-key.post'
import copiaSyncPostHandler from '~~/server/api/integrations/copia/sync.post'
import pendingSyncsGetHandler from '~~/server/api/integrations/copia/pending-syncs.get'

describe('Copia User-Specific API Keys & EULA Compliance Suite', () => {
  const testUserId = 'usr-engineer-01'

  beforeEach(() => {
    clearUserCopiaKey(testUserId)
  })

  describe('User Copia Key Store (copiaUserKeyStore.ts)', () => {
    it('saves and retrieves personal API key', () => {
      setUserCopiaKey(testUserId, 'copia_pat_valid_personal_key_1234')
      expect(getUserCopiaKey(testUserId)).toBe('copia_pat_valid_personal_key_1234')
    })

    it('rejects generic service account keys with EULA compliance error', () => {
      expect(() => setUserCopiaKey(testUserId, 'service-user')).toThrowError(/EULA Compliance Violation/)
      expect(() => setUserCopiaKey(testUserId, 'heimdall-probe')).toThrowError(/EULA Compliance Violation/)
      expect(() => setUserCopiaKey(testUserId, 'shared-token-plant')).toThrowError(/EULA Compliance Violation/)
    })

    it('masks personal API keys safely', () => {
      expect(maskApiKey('copia_pat_998877665544332211')).toBe('copi••••••••2211')
      expect(maskApiKey('')).toBe('')
    })
  })

  describe('Copia Key API Endpoints', () => {
    it('GET /api/user/copia-key reports hasKey: false when key not configured', async () => {
      const event = {
        context: { auth: { user: { id: testUserId } } },
        node: { req: { url: `/api/user/copia-key?userId=${testUserId}` } }
      } as any

      const res = await copiaKeyGetHandler(event)
      expect(res.hasKey).toBe(false)
      expect(res.maskedKey).toBeNull()
    })

    it('POST /api/user/copia-key rejects generic service key with 400', async () => {
      const event = {
        context: { auth: { user: { id: testUserId } } },
        node: { req: { method: 'POST', url: '/api/user/copia-key' } },
        _body: { userId: testUserId, apiKey: 'service-user' }
      } as any

      await expect(copiaKeyPostHandler(event)).rejects.toMatchObject({
        statusCode: 400
      })
    })

    it('POST /api/user/copia-key saves personal key and returns masked representation', async () => {
      const event = {
        context: { auth: { user: { id: testUserId } } },
        node: { req: { method: 'POST', url: '/api/user/copia-key' } },
        _body: { userId: testUserId, apiKey: 'copia_pat_engineer_secret_key_8899' }
      } as any

      const res = await copiaKeyPostHandler(event)
      expect(res.success).toBe(true)
      expect(res.hasKey).toBe(true)
      expect(res.maskedKey).toContain('••••••••')
      expect(getUserCopiaKey(testUserId)).toBe('copia_pat_engineer_secret_key_8899')
    })
  })

  describe('Copia Cloud Sync Gating (EULA Anti-Pooling Enforcement)', () => {
    it('rejects sync without user API key with 400 EULA compliance error', async () => {
      clearUserCopiaKey(testUserId)

      const event = {
        context: { auth: { user: { id: testUserId, email: 'tech@plant.com' } } },
        node: { req: { method: 'POST', url: '/api/integrations/copia/sync' } },
        _body: { syncId: 'sync-test-01', userId: testUserId }
      } as any

      await expect(copiaSyncPostHandler(event)).rejects.toMatchObject({
        statusCode: 400
      })
    })

    it('rejects sync with service user or shared key with 400 EULA compliance error', async () => {
      const event = {
        context: { auth: { user: { id: testUserId, email: 'tech@plant.com' } } },
        node: { req: { method: 'POST', url: '/api/integrations/copia/sync' } },
        _body: { syncId: 'sync-test-01', userId: testUserId, apiKey: 'shared-pool-key' }
      } as any

      await expect(copiaSyncPostHandler(event)).rejects.toMatchObject({
        statusCode: 400
      })
    })

    it('relays the backend result when a user-specific personal key is provided, and a backend failure as an error', async () => {
      const event = {
        context: { auth: { user: { id: testUserId, email: 'tech@plant.com', name: 'Alex' } } },
        headers: new Headers({ cookie: 'better-auth.session_token=tok.sig' }),
        node: { req: { method: 'POST', url: '/api/integrations/copia/sync', headers: { cookie: 'better-auth.session_token=tok.sig' } } },
        _body: {
          syncId: 'sync-test-01',
          userId: testUserId,
          apiKey: 'copia_pat_personal_alex_99',
          userEmail: 'alex@plant.com'
        }
      } as any

      const backendResult = { success: true, syncId: 'sync-test-01', cloudCommitHash: 'abc123', userEmail: 'tech@plant.com' }
      const calls: Array<{ url: string; opts: any }> = []
      vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => { calls.push({ url, opts }); return backendResult }))
      try {
        const res = await copiaSyncPostHandler(event)
        expect(res).toEqual(backendResult)
        expect(calls[0].url).toMatch(/\/api\/v1\/copia\/sync-cloud$/)
        expect(calls[0].opts.headers.Authorization).toBe('Bearer tok')
        // Attributed to the session user; an e-mail in the body is ignored.
        expect(calls[0].opts.body.userEmail).toBe('tech@plant.com')

        // Backend down: an error, never a simulated success with an invented commit hash.
        vi.stubGlobal('$fetch', vi.fn(async () => { throw new Error('ECONNREFUSED') }))
        await expect(copiaSyncPostHandler(event)).rejects.toMatchObject({ statusCode: 502 })

        // Backend refuses: its status reaches the client.
        vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('nope'), { response: { status: 403 }, data: { message: 'Forbidden' } }) }))
        await expect(copiaSyncPostHandler(event)).rejects.toMatchObject({ statusCode: 403 })
      } finally {
        vi.unstubAllGlobals()
      }
    })

    it('GET /api/integrations/copia/pending-syncs relays the caller\'s backend list and invents none', async () => {
      const event = {
        context: {},
        headers: new Headers({ cookie: 'better-auth.session_token=tok.sig' }),
        node: { req: { url: '/api/integrations/copia/pending-syncs', headers: { cookie: 'better-auth.session_token=tok.sig' } } }
      } as any
      const record = { syncId: 's-1', deviceId: 'IPC-7', serviceUserAuthor: 'heimdall-probe <heimdall-probe@internal>', status: 'PendingUserAuthorization' }
      const calls: Array<{ url: string; opts: any }> = []
      vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => { calls.push({ url, opts }); return [record] }))
      try {
        const res = await pendingSyncsGetHandler(event)
        expect(res).toEqual({ pendingSyncs: [record], total: 1 })
        expect(calls[0].url).toMatch(/\/api\/v1\/copia\/pending-syncs$/)
        expect(calls[0].opts.headers.Authorization).toBe('Bearer tok')

        // Backend down: an error, not a sample record.
        vi.stubGlobal('$fetch', vi.fn(async () => { throw new Error('ECONNREFUSED') }))
        await expect(pendingSyncsGetHandler(event)).rejects.toMatchObject({ statusCode: 502 })
      } finally {
        vi.unstubAllGlobals()
      }
    })
  })
})
