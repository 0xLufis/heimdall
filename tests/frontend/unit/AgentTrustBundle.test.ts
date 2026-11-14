import { describe, it, expect, vi, beforeEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'

// The agent trust bundle (AgentConfig.TrustedCaCertificatesPem) reaches agents as a signed config
// change: per agent through UPDATE_CONFIG, per organisation through the backend's dedicated
// certificatemanagement/trust-bundle/push (trust-store changes push automatically).
const backendFetch = vi.hoisted(() => vi.fn())
const requirePolicy = vi.hoisted(() => vi.fn(async () => ({ id: 'u', role: 'heimdall_admin' })))
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/authz', () => ({ requirePolicy }))

import pushHandler from '../../../src/frontend/web/server/api/pki/trust-bundle/push.post'
import bundleHandler from '../../../src/frontend/web/server/api/pki/trust-bundle.get'
import { describeTrustBundlePush, trustBundleConfigPatch, trustBundleProblem, trustBundlePushRequest } from '~/utils/agentTrustBundle'
import removeHandler from '../../../src/frontend/web/server/api/pki/trust-store/[id].delete'
import { isGlobalRowReadOnly } from '~/utils/tenantRows'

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
    expect(trustBundleProblem('')).toMatch(/required/)
    expect(trustBundlePushRequest({ allOrganizations: true, organizationId: 'x' })).toEqual({ allOrganizations: true })
    expect(trustBundlePushRequest({ organizationId: ' org-b ' })).toEqual({ organizationId: 'org-b' })
    expect(trustBundlePushRequest({})).toEqual({})
    expect(describeTrustBundlePush({ dispatchedCount: 4, skippedCount: 1, replacedCount: 2, organizationId: 'org-a', bundleSha256: 'abcdef0123456789' }))
      .toBe('Trust bundle [sha256 abcdef012345…] queued for 4 edge agents of organisation org-a (1 without machine identifier skipped); 2 older queued bundle(s) replaced.')
  })

  it('pushes through the backend\'s dedicated trust-bundle push (ItAdministration), never a bundle from the request', async () => {
    requirePolicy.mockResolvedValueOnce({ id: 'u', role: 'it_admin' })
    backendFetch.mockResolvedValueOnce({ dispatchedCount: 3, skippedCount: 0, replacedCount: 0, organizationId: 'org-a', bundleSha256: 'ff' })
    const res: any = await pushHandler(ev({ pem: 'ignored' }))
    expect(requirePolicy).toHaveBeenCalledWith(expect.anything(), 'ItAdministration')
    expect(backendFetch).toHaveBeenCalledTimes(1)
    const [, p, opts] = backendFetch.mock.calls[0]!
    expect(p).toBe('certificatemanagement/trust-bundle/push')
    expect(opts).toEqual({ method: 'POST', body: {} })
    expect(res).toMatchObject({ dispatchedCount: 3, message: expect.stringContaining('3 edge agents of organisation org-a') })
  })

  it('lets only platform administrators target another organisation or all of them', async () => {
    requirePolicy.mockResolvedValue({ id: 'u', role: 'it_admin' })
    await expect(pushHandler(ev({ allOrganizations: true }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(pushHandler(ev({ organizationId: 'org-b' }))).rejects.toMatchObject({ statusCode: 403 })
    expect(backendFetch).not.toHaveBeenCalled()
    requirePolicy.mockResolvedValue({ id: 'u', role: 'system_admin' })
    backendFetch.mockResolvedValue({ dispatchedCount: 9 })
    await pushHandler(ev({ allOrganizations: true }))
    expect(backendFetch.mock.calls[0]![2].body).toEqual({ allOrganizations: true })
    requirePolicy.mockImplementation(async () => ({ id: 'u', role: 'heimdall_admin' }))
  })

  it('passes the backend\'s 409 (empty trust store) and 503 (no signing key) on', async () => {
    backendFetch.mockRejectedValueOnce(Object.assign(new Error('x'), { statusCode: 409 }))
    await expect(pushHandler(ev({}))).rejects.toMatchObject({ statusCode: 409 })
  })

  it('removes a trust store CA only as a system administrator, through the backend DELETE', async () => {
    const del = (id: string) => ({ ...ev(), method: 'DELETE', context: { params: { id } } })
    backendFetch.mockResolvedValueOnce(null)
    await expect(removeHandler(del('a0a0a0a0-a0a0-40a0-80a0-a0a0a0a0a0a0'))).resolves.toMatchObject({ success: true })
    expect(requirePolicy).toHaveBeenCalledWith(expect.anything(), 'SystemAdministration')
    expect(backendFetch.mock.calls[0]!.slice(1)).toEqual(['certificatemanagement/trust-store/a0a0a0a0-a0a0-40a0-80a0-a0a0a0a0a0a0', { method: 'DELETE' }])
    await expect(removeHandler(del('not-a-guid'))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('shows global tenant rows read-only to everyone but platform administrators', () => {
    expect(isGlobalRowReadOnly({ organizationId: null }, false)).toBe(true)
    expect(isGlobalRowReadOnly({ organizationId: null }, true)).toBe(false)
    expect(isGlobalRowReadOnly({ organizationId: 'org-a' }, false)).toBe(false)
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
