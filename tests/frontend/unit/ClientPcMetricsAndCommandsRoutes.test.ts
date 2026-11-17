import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// BFF routes of the client PC page: GET /api/clients/[id]/metrics and GET /api/clients/[id]/commands.
// Both check the caller, call the backend as that caller (session bearer + organisation from
// backendAuthHeaders, never anonymously) and pass only their documented query parameters through.
const state = vi.hoisted(() => ({
  user: null as null | { id: string; name?: string; email?: string; role: string },
  headers: {} as Record<string, string>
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

import metricsHandler from '../../../src/frontend/web/server/api/clients/[id]/metrics.get'
import commandsHandler from '../../../src/frontend/web/server/api/clients/[id]/commands.get'
import { backendAuthHeaders } from '../../../src/frontend/web/server/utils/backendProxy'

const PC = '7b0c5c1e-4a53-4f0e-9a55-0d0f4d0c2a11'

function ev(route: 'metrics' | 'commands', search = '', id: string | null = PC) {
  const url = `/api/clients/${id}/${route}${search}`
  return { method: 'GET', context: { params: id === null ? {} : { id } }, headers: new Headers(), node: { req: { method: 'GET', url, headers: {} }, res: {} }, path: url } as any
}

describe('client PC metrics and commands BFF routes', () => {
  let fetchMock: ReturnType<typeof vi.fn>

  beforeEach(() => {
    state.user = { id: 'u-eng', name: 'Eva', role: 'engineer' }
    state.headers = { Authorization: 'Bearer session-token', 'X-Organization-Id': 'org-a' }
    fetchMock = vi.fn(async () => ({ items: [], points: [] }))
    vi.stubGlobal('$fetch', fetchMock)
    vi.spyOn(console, 'warn').mockImplementation(() => {})
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('metrics: calls the backend as the caller and passes from, to and resolution through', async () => {
    const answer = {
      controllerId: PC, from: '2026-11-15T08:00:00Z', to: '2026-11-16T08:00:00Z', resolutionSeconds: 60, retentionDays: 30,
      points: [{ t: '2026-11-16T07:54:00Z', cpuPercent: 21.8, memoryPercent: null, diskFreeBytes: 128849018880, samples: 12 }]
    }
    fetchMock.mockResolvedValueOnce(answer)
    const search = '?from=2026-11-15T08:00:00Z&to=2026-11-16T08:00:00Z&resolution=minute&organizationId=org-b&limit=9'
    const result = await metricsHandler(ev('metrics', search))

    expect(result).toEqual(answer) // nulls, gaps and the retention (newer backends) reach the page untouched
    expect(fetchMock).toHaveBeenCalledTimes(1)
    const [url, options] = fetchMock.mock.calls[0]!
    expect(url).toBe(`http://backend/api/v1/ClientPc/${PC}/metrics`)
    expect(options.method).toBe('GET')
    expect(options.headers).toEqual({ Authorization: 'Bearer session-token', 'X-Organization-Id': 'org-a' })
    expect(options.query).toEqual({ from: '2026-11-15T08:00:00Z', to: '2026-11-16T08:00:00Z', resolution: 'minute' })
    expect(backendAuthHeaders).toHaveBeenCalled()
  })

  it('metrics: sends no query when none was given (the backend defaults to the last 24 hours, auto)', async () => {
    await metricsHandler(ev('metrics'))
    expect(fetchMock.mock.calls[0]![1].query).toEqual({})
    await metricsHandler(ev('metrics', '?from=&resolution=%20'))
    expect(fetchMock.mock.calls[1]![1].query).toEqual({})
  })

  it('metrics: any signed-in role may read; anonymous callers get 401 and nothing is fetched', async () => {
    state.user = { id: 'u-tech', role: 'technician' }
    await expect(metricsHandler(ev('metrics'))).resolves.toBeDefined()
    state.user = null
    await expect(metricsHandler(ev('metrics'))).rejects.toMatchObject({ statusCode: 401 })
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('commands: calls the backend as the caller and passes status and limit through', async () => {
    const answer = {
      items: [{ id: 'c-1', type: 'UPDATE_CONFIG', status: 'queued', createdAt: '2026-11-16T07:54:00Z', createdBy: 'Eva', deliveredAt: null, completedAt: null, result: null, summary: 'Update the agent configuration (2 settings)' }]
    }
    fetchMock.mockResolvedValueOnce(answer)
    const result = await commandsHandler(ev('commands', '?status=queued&limit=20&from=2026-01-01&payload=1'))

    expect(result).toEqual(answer)
    const [url, options] = fetchMock.mock.calls[0]!
    expect(url).toBe(`http://backend/api/v1/AgentCommand/${PC}`)
    expect(options.headers).toEqual({ Authorization: 'Bearer session-token', 'X-Organization-Id': 'org-a' })
    expect(options.query).toEqual({ status: 'queued', limit: '20' })

    await commandsHandler(ev('commands'))
    expect(fetchMock.mock.calls[1]![1].query).toEqual({})
  })

  it('commands: needs the EndpointConfigManagement policy (403 for a technician, 401 anonymous)', async () => {
    state.user = { id: 'u-tech', role: 'technician' }
    await expect(commandsHandler(ev('commands'))).rejects.toMatchObject({ statusCode: 403 })
    state.user = null
    await expect(commandsHandler(ev('commands'))).rejects.toMatchObject({ statusCode: 401 })
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('refuses to call the backend without a session bearer (never as anonymous dev traffic)', async () => {
    state.headers = {}
    await expect(metricsHandler(ev('metrics'))).rejects.toMatchObject({ statusCode: 401 })
    await expect(commandsHandler(ev('commands'))).rejects.toMatchObject({ statusCode: 401 })
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('passes backend refusals on with their status and hides backend failures behind 502', async () => {
    fetchMock.mockRejectedValueOnce(Object.assign(new Error('nf'), { response: { status: 404 }, data: { message: 'Client PC was not found.' } }))
    await expect(commandsHandler(ev('commands'))).rejects.toMatchObject({ statusCode: 404 })
    fetchMock.mockRejectedValueOnce(Object.assign(new Error('bad'), { response: { status: 400 }, data: { message: "resolution must be 'auto' or 'minute'." } }))
    await expect(metricsHandler(ev('metrics', '?resolution=weekly'))).rejects.toMatchObject({ statusCode: 400 })
    fetchMock.mockRejectedValueOnce(new Error('ECONNREFUSED'))
    await expect(metricsHandler(ev('metrics'))).rejects.toMatchObject({ statusCode: 502 })
  })

  it('rejects a missing or path-escaping id', async () => {
    await expect(metricsHandler(ev('metrics', '', null))).rejects.toMatchObject({ statusCode: 400 })
    await expect(commandsHandler(ev('commands', '', '../users'))).rejects.toMatchObject({ statusCode: 400 })
    expect(fetchMock).not.toHaveBeenCalled()
  })
})
