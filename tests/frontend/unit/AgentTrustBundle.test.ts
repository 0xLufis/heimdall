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

import { describeTrustBundlePush, trustBundleConfigPatch, trustBundleProblem, trustBundlePushRequest } from '~/utils/agentTrustBundle'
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

  it('shows global tenant rows read-only to everyone but platform administrators', () => {
    expect(isGlobalRowReadOnly({ organizationId: null }, false)).toBe(true)
    expect(isGlobalRowReadOnly({ organizationId: null }, true)).toBe(false)
    expect(isGlobalRowReadOnly({ organizationId: 'org-a' }, false)).toBe(false)
  })

  it('the agent command dialog edits the trust bundle and gates UPDATE_CONFIG on EndpointConfigManagement', () => {
    const source = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/components/controllers/ControllerCommandModal.vue'), 'utf-8')
    expect(source).toContain('trustBundleConfigPatch(trustBundlePem.value)')
    expect(source).toContain("apiV1<string>('certificatemanagement/trust-bundle'")
    expect(source).toContain("commandType.value === 'UPDATE_CONFIG' ? 'canManageEndpoints' : 'canExecuteRemote'")
  })
})
