import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Revocation reasons on the PKI page and the anonymous CRL / OCSP forwarding on the web origin.
const state = vi.hoisted(() => ({ role: 'system_admin' }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: { id: 'u', email: 'u@x', role: state.role }, session: { token: 'tok', activeOrganizationId: 'org-a' } })) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))
import revokeHandler from '~~/server/api/pki/certificates/[id]/revoke.post'
import { forwardPkiPublic, ocspGetSegment } from '~~/server/utils/pkiPublicProxy'

const proxied: Array<{ target: string; opts: any; headers: Record<string, unknown> }> = []
const fakeProxy = (async (event: any, target: string, opts: any) => { proxied.push({ target, opts, headers: { ...event.node.req.headers } }); return 'proxied' }) as any
const crlHandler = (e: any) => forwardPkiPublic(e, 'crl', fakeProxy)
const ocspPost = (e: any) => forwardPkiPublic(e, 'ocsp', fakeProxy)
const ocspGet = (e: any) => forwardPkiPublic(e, `ocsp/${e.context.params.request}`, fakeProxy)
import { crlDownloadPath, normalizeIssuedCertificate, normalizeRevocationReason, revocationReasonLabel } from '~/utils/pki'

const ID = 'a0a0a0a0-a0a0-40a0-80a0-a0a0a0a0a0a0'

function ev(method: string, path: string, opts: { body?: unknown; params?: Record<string, unknown>; headers?: Record<string, string> } = {}) {
  const headers = { cookie: 'better-auth.session_token=tok.sig', authorization: 'Bearer leaked', 'x-organization-id': 'org-x', 'content-type': 'application/json', ...(opts.headers ?? {}) }
  return { method, path, context: { params: opts.params ?? {} }, headers: new Headers(headers), node: { req: { method, url: path, headers }, res: {} }, _requestBody: opts.body === undefined ? undefined : JSON.stringify(opts.body) } as any
}

let calls: Array<{ url: string; opts: any }> = []
beforeEach(() => {
  calls = []
  proxied.length = 0
  state.role = 'system_admin'
  process.env.BACKEND_API_URL = 'http://backend.test'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => { calls.push({ url, opts }); return { message: 'ok', certificate: { id: ID, status: 'Revoked', revocationReason: opts.body?.reason ?? 'Unspecified', revokedAt: '2026-11-13T09:00:00Z' } } }))
})
afterEach(() => vi.unstubAllGlobals())

describe('certificate revocation reason', () => {
  it('sends a known reason in its canonical spelling and maps the revoked record', async () => {
    const res: any = await revokeHandler(ev('POST', `/api/pki/certificates/${ID}/revoke`, { params: { id: ID }, body: { reason: 'keycompromise' } }))
    expect(calls[0]).toMatchObject({ url: `http://backend.test/api/v1/certificatemanagement/${ID}/revoke`, opts: { method: 'POST', body: { reason: 'KeyCompromise' } } })
    expect(res).toMatchObject({ status: 'Revoked', revocationReason: 'KeyCompromise', revokedAt: '2026-11-13T09:00:00Z' })
    await revokeHandler(ev('POST', '/x', { params: { id: ID }, body: {} }))
    expect(calls[1].opts.body).toEqual({})
  })

  it('refuses unknown reasons and non-admins', async () => {
    await expect(revokeHandler(ev('POST', '/x', { params: { id: ID }, body: { reason: 'RemoveFromCrl' } }))).rejects.toMatchObject({ statusCode: 400 })
    state.role = 'technician'
    await expect(revokeHandler(ev('POST', '/x', { params: { id: ID }, body: {} }))).rejects.toMatchObject({ statusCode: 403 })
    expect(calls).toHaveLength(0)
  })

  it('labels reasons and links the public CRL', () => {
    expect(normalizeRevocationReason(' superseded ')).toBe('Superseded')
    expect(normalizeRevocationReason('nope')).toBeNull()
    expect(revocationReasonLabel('CessationOfOperation')).toBe('Cessation of operation')
    expect(revocationReasonLabel(null)).toBe('Unspecified')
    expect(normalizeIssuedCertificate({ Id: ID, RevocationReason: 'KeyCompromise', RevokedAt: 'x', RevokedBy: 'it.admin', OrganizationId: 'org-a' })).toMatchObject({ revocationReason: 'KeyCompromise', revokedAt: 'x', revokedBy: 'it.admin', organizationId: 'org-a' })
    expect(crlDownloadPath('pem')).toBe('/api/v1/certificatemanagement/crl?format=pem')
  })
})

describe('anonymous CRL / OCSP on the web origin', () => {
  it('routes the three public paths through the forwarder', async () => {
    const { readFileSync } = await import('node:fs')
    const { resolve } = await import('node:path')
    const web = (p: string) => readFileSync(resolve(__dirname, '../../../src/frontend/web', p), 'utf8')
    expect(web('server/api/v1/certificatemanagement/crl.get.ts')).toContain("forwardPkiPublic(event, 'crl')")
    expect(web('server/api/v1/certificatemanagement/ocsp.post.ts')).toContain("forwardPkiPublic(event, 'ocsp')")
    expect(web('server/api/v1/certificatemanagement/ocsp/[...request].get.ts')).toContain('forwardPkiPublic(event, `ocsp/${request}`)')
  })

  it('forwards the CRL with its query and without any caller credentials', async () => {
    await crlHandler(ev('GET', '/api/v1/certificatemanagement/crl?ca=ABC&format=pem'))
    expect(proxied[0].target).toBe('http://backend.test/api/v1/certificatemanagement/crl?ca=ABC&format=pem')
    expect(Object.keys(proxied[0].headers).map(k => k.toLowerCase())).not.toEqual(expect.arrayContaining(['cookie']))
    expect(proxied[0].headers.authorization).toBeUndefined()
    expect(proxied[0].headers['x-organization-id']).toBeUndefined()
  })

  it('forwards OCSP POST and GET (base64 request re-encoded as one segment)', async () => {
    await ocspPost(ev('POST', '/api/v1/certificatemanagement/ocsp', { headers: { 'content-type': 'application/ocsp-request', 'content-length': '80' } }))
    expect(proxied[0]).toMatchObject({ target: 'http://backend.test/api/v1/certificatemanagement/ocsp', opts: { headers: { 'content-type': 'application/ocsp-request' } } })
    await ocspGet(ev('GET', '/api/v1/certificatemanagement/ocsp/MEow/Q+A=', { params: { request: 'MEow/Q+A=' } }))
    expect(proxied[1].target).toBe(`http://backend.test/api/v1/certificatemanagement/ocsp/${encodeURIComponent('MEow/Q+A=')}`)
    await expect(ocspPost(ev('POST', '/x', { headers: { 'content-length': String(1024 * 1024) } }))).rejects.toMatchObject({ statusCode: 413 })
    await expect(ocspGet(ev('GET', '/x', { params: { request: '../../trust-store' } }))).rejects.toMatchObject({ statusCode: 400 })
    expect(ocspGetSegment('%2E%2E')).toBeNull()
  })
})
