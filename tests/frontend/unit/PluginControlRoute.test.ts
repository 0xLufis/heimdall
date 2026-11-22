import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// POST /api/clients/[id]/plugin-control: EndpointConfigManagement, the caller's session headers, only the documented
// fields of the operation, backend refusals with their status.
const state = vi.hoisted(() => ({
  user: null as null | { id: string; name?: string; role: string },
  headers: {} as Record<string, string>,
  body: undefined as unknown
}))

vi.mock('../../../src/frontend/web/server/utils/authHelper', () => ({
  getAuthenticatedUser: vi.fn(async (_event: unknown, requireAuth?: boolean) => {
    if (!state.user && requireAuth) throw Object.assign(new Error('Unauthorized'), { statusCode: 401 })
    return state.user ?? undefined
  })
}))
vi.mock('../../../src/frontend/web/server/utils/backendProxy', () => ({
  backendAuthHeaders: vi.fn(async () => state.headers),
  sanitizeProxyPath: (p: string) => (/(^|\/)\.\.(\/|$)|%2f/i.test(p) ? null : p)
}))
vi.mock('../../../src/frontend/web/server/utils/backendBaseUrl', () => ({ backendBaseUrl: () => 'http://backend' }))
vi.mock('../../../src/frontend/web/server/utils/adminRoleDelegation', () => ({ fetchAdminRoleDelegation: vi.fn(async () => null) }))

import handler from '../../../src/frontend/web/server/api/clients/[id]/plugin-control.post'

const PC = '7b0c5c1e-4a53-4f0e-9a55-0d0f4d0c2a11'
function ev(id: string | null = PC) {
  const url = `/api/clients/${id}/plugin-control`
  return { method: 'POST', context: { params: id === null ? {} : { id } }, headers: new Headers(), node: { req: { method: 'POST', url, headers: {} }, res: {} }, path: url, _requestBody: state.body } as any
}

describe('plugin-control BFF route', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  beforeEach(() => {
    state.user = { id: 'u-eng', name: 'Eva', role: 'engineer' }
    state.headers = { Authorization: 'Bearer session-token', 'X-Organization-Id': 'org-a' }
    state.body = { pluginId: 'Acme.Gauge', operation: 'Restart', configuration: { token: 'x' } }
    fetchMock = vi.fn(async () => ({ message: 'Command queued successfully' }))
    vi.stubGlobal('$fetch', fetchMock)
    vi.spyOn(console, 'warn').mockImplementation(() => {})
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('queues as the caller with only the fields of the operation', async () => {
    await expect(handler(ev())).resolves.toEqual({ message: 'Command queued successfully' })
    const [url, options] = fetchMock.mock.calls[0]!
    expect(url).toBe(`http://backend/api/v1/AgentCommand/${PC}/plugin-control`)
    expect(options.method).toBe('POST')
    expect(options.headers).toEqual({ Authorization: 'Bearer session-token', 'X-Organization-Id': 'org-a' })
    expect(options.body).toEqual({ pluginId: 'acme.gauge', operation: 'restart' })
  })

  it('passes a configure with enabled and configuration through', async () => {
    state.body = { pluginId: 'heimdall.kiosk-browser', operation: 'configure', enabled: true, configuration: { stationId: 'OP10' } }
    await handler(ev())
    expect(fetchMock.mock.calls[0]![1].body).toEqual({ pluginId: 'heimdall.kiosk-browser', operation: 'configure', enabled: true, configuration: { stationId: 'OP10' } })
  })

  it('needs EndpointConfigManagement (403 for a technician, 401 anonymous)', async () => {
    state.user = { id: 'u-tech', role: 'technician' }
    await expect(handler(ev())).rejects.toMatchObject({ statusCode: 403 })
    state.user = null
    await expect(handler(ev())).rejects.toMatchObject({ statusCode: 401 })
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('refuses an invalid id or body before calling the backend', async () => {
    await expect(handler(ev('../users'))).rejects.toMatchObject({ statusCode: 400 })
    await expect(handler(ev(null))).rejects.toMatchObject({ statusCode: 400 })
    state.body = { pluginId: 'acme.gauge', operation: 'uninstall' }
    await expect(handler(ev())).rejects.toMatchObject({ statusCode: 400 })
    state.body = { pluginId: 'acme.gauge', operation: 'configure', configuration: 'all' }
    await expect(handler(ev())).rejects.toMatchObject({ statusCode: 400 })
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('passes backend refusals on with their status and text', async () => {
    fetchMock.mockRejectedValueOnce(Object.assign(new Error('f'), { response: { status: 403 }, data: { message: 'Only system administrators may control a client PC without an organisation.' } }))
    await expect(handler(ev())).rejects.toMatchObject({ statusCode: 403, statusMessage: expect.stringContaining('client PC without an organisation') })
    fetchMock.mockRejectedValueOnce(Object.assign(new Error('c'), { response: { status: 409 }, data: { message: 'The client PC has not reported a machine identifier yet.' } }))
    await expect(handler(ev())).rejects.toMatchObject({ statusCode: 409 })
  })
})
