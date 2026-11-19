import { describe, it, expect, vi, beforeEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'

// PKI administration: /api/pki/* routes check ItAdministration, validate input like the browser and
// call backend certificatemanagement/* as the caller.
const backendFetch = vi.hoisted(() => vi.fn())
const requirePolicy = vi.hoisted(() => vi.fn(async () => ({ id: 'u', role: 'it_admin' })))
vi.mock('../../../src/frontend/web/server/utils/backendFetch', () => ({ backendFetch }))
vi.mock('../../../src/frontend/web/server/utils/authz', () => ({ requirePolicy }))

import caHandler from '../../../src/frontend/web/server/api/pki/ca.get'
import selfSignedHandler from '../../../src/frontend/web/server/api/pki/ca/self-signed.post'
import csrHandler from '../../../src/frontend/web/server/api/pki/ca/csr.post'
import completeHandler from '../../../src/frontend/web/server/api/pki/ca/complete.post'
import trustStoreHandler from '../../../src/frontend/web/server/api/pki/trust-store.get'
import trustImportHandler from '../../../src/frontend/web/server/api/pki/trust-store.post'
import disableHandler from '../../../src/frontend/web/server/api/pki/trust-store/[id]/disable.post'
import enableHandler from '../../../src/frontend/web/server/api/pki/trust-store/[id]/enable.post'
import trustBundleHandler from '../../../src/frontend/web/server/api/pki/trust-bundle.get'
import trustRemoveHandler from '../../../src/frontend/web/server/api/pki/trust-store/[id].delete'
import rootCaImportHandler from '../../../src/frontend/web/server/api/pki/root-ca/import.post'
import certificatesHandler from '../../../src/frontend/web/server/api/pki/certificates.get'
import issueHandler from '../../../src/frontend/web/server/api/pki/certificates.post'
import revokeHandler from '../../../src/frontend/web/server/api/pki/certificates/[id]/revoke.post'
import validateHandler from '../../../src/frontend/web/server/api/pki/validate.post'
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
    await expect(trustStoreHandler(ev())).rejects.toMatchObject({ statusCode: 403 })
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
      ['trust-store disable', () => disableHandler(ev({}, ID))],
      ['trust-store enable', () => enableHandler(ev({}, ID))],
      ['trust-store delete', () => trustRemoveHandler(ev({}, ID))],
      ['self-signed root', () => selfSignedHandler(ev({ subject: 'CN=Heimdall Root' }))],
      ['subordinate CSR', () => csrHandler(ev({ subject: 'CN=Heimdall Issuing CA' }))],
      ['subordinate completion', () => completeHandler(ev({ certificatePem: PEM }))],
      ['root CA import', () => rootCaImportHandler(ev({ rawPem: PEM }))]
    ]
    for (const [name, call] of writes) {
      requirePolicy.mockClear()
      await expect(call(), name).rejects.toMatchObject({ statusCode: 403 })
      expect(requirePolicy, name).toHaveBeenCalledWith(expect.anything(), 'SystemAdministration')
    }
    expect(backendFetch).not.toHaveBeenCalled()

    // Reading stays ItAdministration.
    backendFetch.mockResolvedValueOnce([])
    await expect(trustStoreHandler(ev())).resolves.toEqual([])
  })

  it('the PKI page offers trust and CA changes to system administrators only', () => {
    const root = path.resolve(__dirname, '../../../src/frontend/web/app')
    const capabilities = (file: string) => [...fs.readFileSync(path.join(root, file), 'utf-8').matchAll(/<RbacButton[^>]*capability="(\w+)"/g)].map(m => m[1])
    expect(capabilities('components/pki/TrustStoreTable.vue')).toEqual(['canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem'])
    expect(capabilities('components/pki/HeimdallCaPanel.vue')).toEqual(['canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem', 'canAdministerSystem'])
  })

  it('reads the CA status, trust store and issued certificates', async () => {
    backendFetch.mockImplementation(async (_e: unknown, p: string) => {
      if (p === 'certificatemanagement/root-ca') return { Id: ID, CommonName: 'CN=Heimdall', ProfileName: 'heimdall-self-signed', RawPem: PEM }
      if (p === 'certificatemanagement/trust-store') return [{ id: ID, subject: 'CN=Root', source: 'ad', status: 'Active' }]
      if (p === 'certificatemanagement') return [{ id: ID, commonName: 'ipc-1', status: 'Active' }]
      throw new Error(p)
    })
    expect(await caHandler(ev())).toMatchObject({ commonName: 'CN=Heimdall', profileName: 'heimdall-self-signed', rawPem: PEM })
    expect(await trustStoreHandler(ev())).toEqual([expect.objectContaining({ subject: 'CN=Root' })])
    expect(await certificatesHandler(ev())).toEqual([expect.objectContaining({ commonName: 'ipc-1' })])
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

  it('disables and enables a trusted CA by GUID only', async () => {
    backendFetch.mockResolvedValue({ id: ID, subject: 'CN=Root', status: 'Disabled' })
    expect(await disableHandler(ev({}, ID))).toMatchObject({ status: 'Disabled' })
    expect(backendFetch.mock.calls[0]![1]).toBe(`certificatemanagement/trust-store/${ID}/disable`)
    await enableHandler(ev({}, ID))
    expect(backendFetch.mock.calls[1]![1]).toBe(`certificatemanagement/trust-store/${ID}/enable`)
    await expect(disableHandler(ev({}, '../root-ca'))).rejects.toMatchObject({ statusCode: 400 })
  })

  it('runs the subordinate CA flow: CSR, then the signed certificate with its chain', async () => {
    backendFetch.mockResolvedValueOnce({ Id: ID, Subject: 'CN=Heimdall Issuing CA', Status: 'PendingSignature', CsrPem: CSR })
    expect(await csrHandler(ev({ subject: 'CN=Heimdall Issuing CA' }))).toEqual({ id: ID, subject: 'CN=Heimdall Issuing CA', status: 'PendingSignature', csrPem: CSR })
    await expect(csrHandler(ev({ subject: 'O=Missing CN' }))).rejects.toMatchObject({ statusCode: 400 })

    backendFetch.mockResolvedValueOnce({ id: ID, commonName: 'CN=Heimdall Issuing CA', profileName: 'heimdall-subordinate' })
    await completeHandler(ev({ certificatePem: PEM, chainPem: PEM }))
    expect(backendFetch.mock.calls.at(-1)!.slice(1)).toEqual(['certificatemanagement/root-ca/subordinate/complete', { method: 'POST', body: { certificatePem: PEM, chainPem: PEM } }])
    await expect(completeHandler(ev({ certificatePem: '' }))).rejects.toMatchObject({ statusCode: 400 })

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

  it('serves the trust bundle as PEM text and validates certificates', async () => {
    backendFetch.mockResolvedValueOnce(PEM)
    expect(await trustBundleHandler(ev())).toBe(PEM)
    expect(backendFetch.mock.calls[0]![2]).toEqual({ responseType: 'text' })

    backendFetch.mockResolvedValueOnce({ valid: true, status: 'Valid' })
    expect(await validateHandler(ev({ certificatePem: PEM }))).toMatchObject({ valid: true })
    await expect(validateHandler(ev({ certificatePem: 'x' }))).rejects.toMatchObject({ statusCode: 400 })
  })
})

describe('PKI page', () => {
  it('is reachable from the Administration navigation for IT administrators', () => {
    const settings = navMenu.find(g => g.heading === 'Administration')
    const item: any = settings?.items.find((i: any) => i.link === '/dashboard/admin/pki')
    expect(item).toMatchObject({ title: 'Certificates & Trust', requiredCapability: 'canManageActiveDirectory' })
  })

  it('the page and its components use only the policy-checked /api/pki routes', () => {
    const root = path.resolve(__dirname, '../../../src/frontend/web/app')
    const sources = ['composables/usePki.ts', 'pages/dashboard/admin/pki/index.vue', 'components/pki/HeimdallCaPanel.vue', 'components/pki/TrustStoreTable.vue', 'components/pki/IssuedCertificatesPanel.vue']
      .map(f => fs.readFileSync(path.join(root, f), 'utf-8'))
    for (const s of sources) expect(s).not.toContain('/api/proxy')
    expect(sources[0]).toContain('/api/pki/trust-store')
  })
})
