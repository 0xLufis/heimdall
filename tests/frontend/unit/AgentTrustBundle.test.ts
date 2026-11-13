import { describe, it, expect, vi, beforeEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'

// The agent trust bundle (AgentConfig.TrustedCaCertificatesPem) reaches agents as a signed config
// change: per agent through UPDATE_CONFIG, per organisation through the SET_MASTER_POLICY fan-out.
const backendFetch = vi.hoisted(() => vi.fn())
const requirePolicy = vi.hoisted(() => vi.fn(async () => ({ id: 'u', role: 'heimdall_admin' })))
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/authz', () => ({ requirePolicy }))

import pushHandler from '../../../src/frontend/web/server/api/pki/trust-bundle/push.post'
import bundleHandler from '../../../src/frontend/web/server/api/pki/trust-bundle.get'
import { describeTrustBundlePush, trustBundleConfigPatch, trustBundleProblem, trustBundlePushBody } from '~/utils/agentTrustBundle'

const PEM = '-----BEGIN CERTIFICATE-----\r\nMIIB\r\n-----END CERTIFICATE-----\r\n'
const PEM2 = `${PEM}-----BEGIN CERTIFICATE-----\nMIIC\n-----END CERTIFICATE-----`

function ev(body?: unknown) {
  return {
    method: body === undefined ? 'GET' : 'POST',
    context: { params: {} },
    headers: new Headers(),
    node: { req: { method: 'POST', url: '/api/pki/trust-bundle/push', headers: {} }, res: { setHeader: vi.fn(), getHeader: vi.fn() } },
    path: '/api/pki/trust-bundle/push',
    _requestBody: body === undefined ? undefined : JSON.stringify(body)
  } as any
}

beforeEach(() => {
  backendFetch.mockReset()
  requirePolicy.mockClear()
})

describe('agent trust bundle', () => {
  it('builds a config patch that sets only TrustedCaCertificatesPem (LF, one trailing newline)', () => {
    expect(trustBundleConfigPatch(PEM)).toEqual({ TrustedCaCertificatesPem: '-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----\n' })
    expect(JSON.parse(trustBundlePushBody(PEM, { kind: 'active-organization' }).policyJson)).toEqual(trustBundleConfigPatch(PEM))
    expect(trustBundlePushBody(PEM, { kind: 'all-organizations' })).toMatchObject({ allOrganizations: true })
    expect(trustBundleProblem('')).toMatch(/required/)
    expect(describeTrustBundlePush({ dispatchedCount: 4, skippedCount: 1 }, { kind: 'active-organization' }, PEM2))
      .toBe('Trust bundle (2 CA certificates) queued for 4 edge agents of the active organisation (1 without machine identifier skipped).')
  })

  it('pushes the backend bundle (never one from the request) through the signed master-policy fan-out', async () => {
    backendFetch.mockImplementation(async (_e: unknown, p: string) => p === 'certificatemanagement/trust-bundle' ? PEM2 : { dispatchedCount: 3, skippedCount: 0 })
    const res: any = await pushHandler(ev({ pem: 'ignored', allOrganizations: false }))
    expect(requirePolicy).toHaveBeenCalledWith(expect.anything(), 'SystemAdministration')
    const [, p, opts] = backendFetch.mock.calls[1]!
    expect(p).toBe('systemsettings/push-agent-master-policy')
    expect(opts.method).toBe('POST')
    expect(opts.body.allOrganizations).toBeUndefined()
    expect(JSON.parse(opts.body.policyJson)).toEqual({ TrustedCaCertificatesPem: trustBundleConfigPatch(PEM2).TrustedCaCertificatesPem })
    expect(res).toMatchObject({ dispatchedCount: 3, message: expect.stringContaining('2 CA certificates') })
  })

  it('pushes to every organisation only for a system administrator', async () => {
    await expect(pushHandler(ev({ allOrganizations: true }))).rejects.toMatchObject({ statusCode: 403 })
    expect(backendFetch).not.toHaveBeenCalled()
    requirePolicy.mockResolvedValueOnce({ id: 'u', role: 'system_admin' })
    backendFetch.mockImplementation(async (_e: unknown, p: string) => p === 'certificatemanagement/trust-bundle' ? PEM : { dispatchedCount: 9 })
    await pushHandler(ev({ allOrganizations: true }))
    expect(backendFetch.mock.calls[1]![2].body.allOrganizations).toBe(true)
  })

  it('refuses to push an empty trust store', async () => {
    backendFetch.mockResolvedValueOnce('')
    await expect(pushHandler(ev({}))).rejects.toMatchObject({ statusCode: 409 })
    expect(backendFetch).toHaveBeenCalledTimes(1)
  })

  it('serves the bundle to any signed-in caller (public CA data)', async () => {
    backendFetch.mockResolvedValueOnce(PEM)
    expect(await bundleHandler(ev())).toBe(PEM)
    expect(requirePolicy).not.toHaveBeenCalled()
    expect(backendFetch.mock.calls[0]!.slice(1)).toEqual(['certificatemanagement/trust-bundle', { responseType: 'text' }])
  })

  it('the agent command dialog edits the trust bundle and gates UPDATE_CONFIG on EndpointConfigManagement', () => {
    const source = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/components/controllers/ControllerCommandModal.vue'), 'utf-8')
    expect(source).toContain('trustBundleConfigPatch(trustBundlePem.value)')
    expect(source).toContain("'/api/pki/trust-bundle'")
    expect(source).toContain("commandType.value === 'UPDATE_CONFIG' ? 'canManageEndpoints' : 'canExecuteRemote'")
  })
})
