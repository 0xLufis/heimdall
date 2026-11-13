import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// backendFetch: a per-call timeout (default 10 s) and a 504 instead of "backend unavailable" when it runs out.
vi.mock('../../../src/frontend/web/server/utils/backendProxy', () => ({
  backendAuthHeaders: vi.fn(async () => ({ Authorization: 'Bearer t' })),
  sanitizeProxyPath: (p: string) => p
}))
vi.mock('../../../src/frontend/web/server/utils/backendBaseUrl', () => ({ backendBaseUrl: () => 'http://backend' }))

import { backendFetch, BACKEND_FETCH_TIMEOUT_MS } from '../../../src/frontend/web/server/utils/backendFetch'

describe('backendFetch timeout', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  beforeEach(() => {
    fetchMock = vi.fn(async () => ({ ok: true }))
    vi.stubGlobal('$fetch', fetchMock)
    vi.spyOn(console, 'warn').mockImplementation(() => {})
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('uses the default timeout unless the call names its own', async () => {
    await backendFetch({} as any, 'inventory')
    expect(fetchMock.mock.calls[0]![1].timeout).toBe(BACKEND_FETCH_TIMEOUT_MS)
    await backendFetch({} as any, 'inventory/machine-import', { method: 'POST', timeoutMs: 120_000 })
    expect(fetchMock.mock.calls[1]![1].timeout).toBe(120_000)
  })

  it('answers 504 when the backend does not answer in time, 502 when it fails', async () => {
    fetchMock.mockRejectedValueOnce(Object.assign(new Error('[POST] aborted'), { cause: Object.assign(new Error('timeout'), { name: 'TimeoutError' }) }))
    await expect(backendFetch({} as any, 'inventory/machine-import', { method: 'POST', timeoutMs: 120_000 }))
      .rejects.toMatchObject({ statusCode: 504, statusMessage: 'The Heimdall backend did not answer within 120 s.' })
    fetchMock.mockRejectedValueOnce(new Error('ECONNREFUSED'))
    await expect(backendFetch({} as any, 'inventory')).rejects.toMatchObject({ statusCode: 502 })
  })
})
