import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'

const state = vi.hoisted(() => ({ role: 'engineer' }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: { id: 'u-1', name: 'U', email: 'u@f.test', role: state.role }, session: { token: 'tok', activeOrganizationId: 'org-1' } })) } }
}))

import crashReportsHandler from '~~/server/api/diagnostics/crash-reports.get'
import AgentCrashReportsPanel from '~/components/diagnostics/AgentCrashReportsPanel.vue'

const ORIGINAL_ENV = { ...process.env }
const event = () => {
  const headers = { cookie: 'better-auth.session_token=tok.sig', host: 'heimdall.test' }
  return {
    context: { params: {} }, method: 'GET', headers: new Headers(headers), path: '/api/diagnostics/crash-reports?clientPcId=pc-1&limit=5',
    node: { req: { headers, method: 'GET', url: '/api/diagnostics/crash-reports?clientPcId=pc-1&limit=5' }, res: { statusCode: 200, setHeader: () => {}, getHeader: () => undefined, end: () => {}, write: () => true } }
  } as any
}

beforeEach(() => {
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.NODE_ENV = 'development'
  process.env.BACKEND_API_URL = 'http://backend:5099'
})
afterEach(() => { process.env = { ...ORIGINAL_ENV }; vi.unstubAllGlobals() })

describe('GET /api/diagnostics/crash-reports', () => {
  it('refuses callers without EndpointConfigManagement', async () => {
    state.role = 'technician'
    await expect(crashReportsHandler(event())).rejects.toMatchObject({ statusCode: 403 })
  })

  it('proxies to the backend as the caller with the query string', async () => {
    state.role = 'engineer'
    const fetchMock = vi.fn(async (_url: string, _init: RequestInit) => new Response('[]', { status: 200, headers: { 'content-type': 'application/json' } }))
    vi.stubGlobal('fetch', fetchMock)
    await crashReportsHandler(event())
    const [url, init] = fetchMock.mock.calls[0]!
    expect(String(url)).toBe('http://backend:5099/api/v1/DiagnosticSnapshot/crash-reports?clientPcId=pc-1&limit=5')
    expect(new Headers(init.headers).get('authorization')).toBe('Bearer tok')
  })
})

describe('AgentCrashReportsPanel', () => {
  it('lists the client PC\'s reports and expands the stack trace', async () => {
    const fetchMock = vi.fn(async () => [{
      id: 'cr-1', clientPcId: 'pc-1', machineIdentifier: 'M', hostname: 'IPC-1', crashedAtUtc: '2026-11-13T00:00:00Z',
      receivedAtUtc: '2026-11-13T00:01:00Z', exitCode: 134, reason: 'Memory limit exceeded', exceptionType: 'OutOfMemoryException',
      stackTrace: 'at Agent.Run()', workingSetBytes: 512 * 1024 * 1024, threadCount: 40
    }])
    vi.stubGlobal('$fetch', fetchMock)
    const wrapper = mount(AgentCrashReportsPanel, { props: { clientPcId: 'pc-1' } })
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/diagnostics/crash-reports', { query: { limit: 20, clientPcId: 'pc-1' } })
    expect(wrapper.text()).toContain('Memory limit exceeded')
    await wrapper.find('button[aria-expanded="false"]').trigger('click')
    expect(wrapper.text()).toContain('at Agent.Run()')
    expect(wrapper.text()).toContain('512 MB')
  })

  it('shows only the reports of the client PC it was last given (review ui-07)', async () => {
    const pending = new Map<string, { resolve: (v: unknown) => void; reject: (e: unknown) => void }>()
    vi.stubGlobal('$fetch', vi.fn((_url: string, options: any) => new Promise((resolve, reject) => { pending.set(options.query.clientPcId, { resolve, reject }) })))
    const report = (pc: string, reason: string) => ({ id: `cr-${pc}`, clientPcId: pc, hostname: pc, crashedAtUtc: '2026-11-13T00:00:00Z', receivedAtUtc: '2026-11-13T00:01:00Z', exitCode: 1, reason })
    const wrapper = mount(AgentCrashReportsPanel, { props: { clientPcId: 'pc-a' } })
    pending.get('pc-a')!.resolve([report('pc-a', 'Reason of A')])
    await flushPromises()
    expect(wrapper.text()).toContain('Reason of A')

    // B is selected while a refresh of A is still running: A's list goes at once, its late answer and error never show.
    await wrapper.find('button').trigger('click')
    await wrapper.setProps({ clientPcId: 'pc-b' })
    expect(wrapper.text()).not.toContain('Reason of A')
    pending.get('pc-b')!.resolve([report('pc-b', 'Reason of B')])
    await flushPromises()
    pending.get('pc-a')!.resolve([report('pc-a', 'Late reason of A')])
    await flushPromises()
    expect(wrapper.text()).toContain('Reason of B')
    expect(wrapper.text()).not.toContain('of A')

    // The same with an error: a refresh of B fails after C was selected.
    await wrapper.find('button').trigger('click')
    await wrapper.setProps({ clientPcId: 'pc-c' })
    pending.get('pc-c')!.resolve([])
    await flushPromises()
    pending.get('pc-b')!.reject(Object.assign(new Error('x'), { statusCode: 500, data: { message: 'Backend of B failed' } }))
    await flushPromises()
    expect(wrapper.text()).not.toContain('Backend of B failed')
    expect(wrapper.text()).toContain('No crash reports.')
  })

  it('explains a 403', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('x'), { statusCode: 403 }) }))
    const wrapper = mount(AgentCrashReportsPanel)
    await flushPromises()
    expect(wrapper.text()).toContain('EndpointConfigManagement')
  })
})
