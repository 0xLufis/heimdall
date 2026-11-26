import { describe, it, expect, vi, beforeEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'

// PKI administration: the remaining /api/pki/* routes (writes the backend does not validate as strictly) check
// ItAdministration, validate input like the browser and
// call backend certificatemanagement/* as the caller.
const backendFetch = vi.hoisted(() => vi.fn())
const requirePolicy = vi.hoisted(() => vi.fn(async () => ({ id: 'u', role: 'it_admin' })))
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/authz', () => ({ requirePolicy }))

import selfSignedHandler from '../../../src/frontend/web/server/api/pki/ca/self-signed.post'
import csrHandler from '../../../src/frontend/web/server/api/pki/ca/csr.post'
import trustImportHandler from '../../../src/frontend/web/server/api/pki/trust-store.post'
import issueHandler from '../../../src/frontend/web/server/api/pki/certificates.post'
import revokeHandler from '../../../src/frontend/web/server/api/pki/certificates/[id]/revoke.post'
import {
  buildIssueRequest, certificatePemProblem, csrPemProblem, expiryState, isTrusted, normalizeTrustedCa,
  pendingSubordinate, subjectProblem
} from '~/utils/pki'
import { navMenu } from '~/constants/menus'

const ID = 'c1b15015-cff1-5825-8ed4-6dfe1627ab63'
const PEM = '-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----'
const CSR = '-----BEGIN CERTIFICATE REQUEST-----\nMIIB\n-----END CERTIFICATE REQUEST-----'

function ev(body?: unknown, id?: string) {
  const headers: Record<string, string> = {}
  return {
    method: body === undefined ? 'GET' : 'POST',
    context: { params: id ? { id } : {} },
    headers: new Headers(),
    node: { req: { method: body === undefined ? 'GET' : 'POST', url: '/api/pki/x', headers }, res: { setHeader: vi.fn(), getHeader: vi.fn() } },
    path: '/api/pki/x',
    _requestBody: body === undefined ? undefined : JSON.stringify(body)
  } as any
}

beforeEach(() => {
  backendFetch.mockReset()
  requirePolicy.mockClear()
  requirePolicy.mockImplementation(async () => ({ id: 'u', role: 'it_admin' }))
})

describe('PKI helpers', () => {
  it('normalizes trust store rows of either casing and finds the pending subordinate request', () => {
    const rows = [
      normalizeTrustedCa({ Id: '1', Subject: 'CN=Root', Source: 'ad', Status: 'Active', IsSelfSigned: true }),
      normalizeTrustedCa({ id: '2', subject: 'CN=Heimdall Issuing CA', source: 'heimdall-subordinate', status: 'PendingSignature', csrPem: CSR })
    ]
    expect(rows[0]).toMatchObject({ id: '1', subject: 'CN=Root', source: 'ad', isSelfSigned: true, rawPem: null })
    expect(pendingSubordinate(rows)?.csrPem).toBe(CSR)
    expect(isTrusted('Superseded')).toBe(true)
    expect(isTrusted('Disabled')).toBe(false)
  })

  it('refuses PEM text without a certificate, with a private key, or empty', () => {
    expect(certificatePemProblem(PEM)).toBeNull()
    expect(certificatePemProblem('')).toMatch(/required/)
    expect(certificatePemProblem('hello')).toMatch(/BEGIN CERTIFICATE/)
    expect(certificatePemProblem(`${PEM}\n-----BEGIN PRIVATE KEY-----\nx\n-----END PRIVATE KEY-----`)).toMatch(/private key/)
    expect(csrPemProblem(CSR)).toBeNull()
    expect(csrPemProblem(PEM)).toMatch(/CERTIFICATE REQUEST/)
  })

  it('accepts only CN-first single-line subjects', () => {
    expect(subjectProblem('CN=Heimdall Issuing CA, O=Factory')).toBeNull()
    expect(subjectProblem('')).toBeNull()
    expect(subjectProblem('O=Factory')).toMatch(/CN=/)
    expect(subjectProblem('CN=a\nb')).toMatch(/single line/)
  })

  it('builds user / computer issuance requests and refuses the server kind', () => {
    expect(buildIssueRequest({ kind: 'server', hostname: 'x' })).toEqual({ problem: expect.stringMatching(/user.*computer/) })
    expect(buildIssueRequest({ kind: 'user' })).toEqual({ problem: expect.stringMatching(/principal name or an e-mail/) })
    expect(buildIssueRequest({ kind: 'computer', hostname: ' ipc-1 ', validityDays: '30', clientPcId: ID }))
      .toEqual({ request: expect.objectContaining({ kind: 'computer', hostname: 'ipc-1', validityDays: 30, clientPcId: ID }) })
    expect(buildIssueRequest({ kind: 'computer', hostname: 'x', validityDays: 0 })).toEqual({ problem: expect.stringMatching(/Validity/) })
    expect(buildIssueRequest({ kind: 'computer', hostname: 'x', clientPcId: 'nope' })).toEqual({ problem: expect.stringMatching(/GUID/) })
  })

  it('classifies expiry for colour coding', () => {
    const now = new Date('2026-11-13T00:00:00Z')
    expect(expiryState('2026-11-01T00:00:00Z', now)).toBe('expired')
    expect(expiryState('2026-11-20T00:00:00Z', now)).toBe('expiring')
    expect(expiryState('2027-11-20T00:00:00Z', now)).toBe('ok')
    expect(expiryState(null, now)).toBe('unknown')
  })
})

describe('PKI BFF routes', () => {
  it('every route checks ItAdministration before calling the backend', async () => {
    requirePolicy.mockRejectedValueOnce(Object.assign(new Error('Forbidden'), { statusCode: 403 }))
    await expect(issueHandler(ev({ kind: 'computer', hostname: 'ipc-1', machineIdentifier: 'MID-1' }))).rejects.toMatchObject({ statusCode: 403 })
    expect(backendFetch).not.toHaveBeenCalled()
    expect(requirePolicy).toHaveBeenCalledWith(expect.anything(), 'ItAdministration')
  })

  it('trust-store and Heimdall CA writes need SystemAdministration too, checked before the backend (review ui-02)', async () => {
    // A tenant IT administrator: ItAdministration yes, SystemAdministration no - as the backend's actions require both.
    requirePolicy.mockImplementation(async (_event: unknown, policy: string) => {
      if (policy === 'SystemAdministration') throw Object.assign(new Error('Forbidden'), { statusCode: 403 })
      return { id: 'u', role: 'it_admin' }
    })
    const writes: Array<[string, () => Promise<unknown>]> = [
      ['trust-store import', () => trustImportHandler(ev({ pem: PEM, source: 'ad' }))],
      ['self-signed root', () => selfSignedHandler(ev({ subject: 'CN=Heimdall Root' }))],
      ['subordinate CSR', () => csrHandler(ev({ subject: 'CN=Heimdall Issuing CA' }))]
    ]
    for (const [name, call] of writes) {
      requirePolicy.mockClear()
      await expect(call(), name).rejects.toMatchObject({ statusCode: 403 })
      expect(requirePolicy, name).toHaveBeenCalledWith(expect.anything(), 'SystemAdministration')
    }
    expect(backendFetch).not.toHaveBeenCalled()
  })

  it('the PKI page offers trust and CA changes to system administrators only', () => {
    const root = path.resolve(__dirname, '../../../src/frontend/web/app')
    const capabilities = (file: string) => [...fs.readFileSync(path.join(root, file), 'utf-8').matchAll(/<RbacButton[^>]*capability="(\w+)"/g)].map(m => m[1])
    expect(capabilities('components/pki/TrustStoreTable.vue')).toEqual(['canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem'])
    expect(capabilities('components/pki/HeimdallCaPanel.vue')).toEqual(['canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem'])
  })

  it('imports trusted CAs with a valid source only', async () => {
    backendFetch.mockResolvedValue([{ id: ID, subject: 'CN=Root', source: 'ad', status: 'Active' }])
    const rows: any = await trustImportHandler(ev({ pem: PEM, source: 'ad', notes: ' AD CS ' }))
    expect(rows).toHaveLength(1)
    expect(backendFetch).toHaveBeenCalledWith(expect.anything(), 'certificatemanagement/trust-store/import',
      { method: 'POST', body: { pem: PEM, source: 'ad', notes: 'AD CS', organizationId: null } })
    await expect(trustImportHandler(ev({ pem: PEM, source: 'heimdall-self-signed' }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(trustImportHandler(ev({ pem: 'nope' }))).rejects.toMatchObject({ statusCode: 400 })
    expect(backendFetch).toHaveBeenCalledTimes(1)
  })

  // The signed certificate is completed by the browser on /api/v1 directly (HeimdallCaPanel checks the PEM first).
  it('runs the subordinate CA flow: the CSR, and a self-signed root', async () => {
    backendFetch.mockResolvedValueOnce({ Id: ID, Subject: 'CN=Heimdall Issuing CA', Status: 'PendingSignature', CsrPem: CSR })
    expect(await csrHandler(ev({ subject: 'CN=Heimdall Issuing CA' }))).toEqual({ id: ID, subject: 'CN=Heimdall Issuing CA', status: 'PendingSignature', csrPem: CSR })
    await expect(csrHandler(ev({ subject: 'O=Missing CN' }))).rejects.toMatchObject({ statusCode: 400 })

    backendFetch.mockResolvedValueOnce({ id: ID, commonName: 'CN=Heimdall Root' })
    await selfSignedHandler(ev({ subject: '' }))
    expect(backendFetch.mock.calls.at(-1)!.slice(1)).toEqual(['certificatemanagement/root-ca/self-signed', { method: 'POST', body: { subject: null } }])
  })

  it('issues user / computer certificates, refuses invalid input before the backend, and revokes', async () => {
    backendFetch.mockResolvedValueOnce({ record: { id: ID, commonName: 'ipc-1' }, certificatePem: PEM, issuerPem: PEM, pkcs12Base64: 'AAA=', pkcs12Password: 'pw' })
    const issued: any = await issueHandler(ev({ kind: 'computer', hostname: 'ipc-1', machineIdentifier: 'MID-1' }))
    expect(issued).toMatchObject({ record: { commonName: 'ipc-1' }, pkcs12Base64: 'AAA=', pkcs12Password: 'pw' })
    expect(backendFetch.mock.calls[0]![2]).toMatchObject({ method: 'POST', body: { kind: 'computer', hostname: 'ipc-1', machineIdentifier: 'MID-1' } })
    await expect(issueHandler(ev({ kind: 'server', hostname: 'srv' }))).rejects.toMatchObject({ statusCode: 400 })
    await expect(issueHandler(ev({ kind: 'user', email: 'a@b', csrPem: PEM }))).rejects.toMatchObject({ statusCode: 400 })
    expect(backendFetch).toHaveBeenCalledTimes(1)

    backendFetch.mockResolvedValueOnce({ Message: 'ok', Certificate: { Id: ID, CommonName: 'ipc-1', Status: 'Revoked' } })
    expect(await revokeHandler(ev({}, ID))).toMatchObject({ id: ID, status: 'Revoked' })
    expect(backendFetch.mock.calls.at(-1)![1]).toBe(`certificatemanagement/${ID}/revoke`)
  })

})

describe('PKI page', () => {
  it('is reachable from the Administration navigation for IT administrators', () => {
    const settings = navMenu.find(g => g.heading === 'Administration')
    const item: any = settings?.items.find((i: any) => i.link === '/dashboard/admin/pki')
    expect(item).toMatchObject({ title: 'Certificates & Trust', requiredCapability: 'canManageActiveDirectory' })
  })

  it('the page and its components call the backend on /api/v1 or the remaining validated /api/pki routes', () => {
    const root = path.resolve(__dirname, '../../../src/frontend/web/app')
    const sources = ['composables/usePki.ts', 'pages/dashboard/admin/pki/index.vue', 'components/pki/HeimdallCaPanel.vue', 'components/pki/TrustStoreTable.vue', 'components/pki/IssuedCertificatesPanel.vue']
      .map(f => fs.readFileSync(path.join(root, f), 'utf-8'))
    for (const s of sources) expect(s).not.toContain('/api/proxy')
    expect(sources[0]).toContain("apiV1<any[]>('certificatemanagement/trust-store')")
    expect(sources[0]).toContain("'/api/pki/trust-store', { method: 'POST'")
  })
})
