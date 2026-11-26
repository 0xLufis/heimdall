import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { buildIssueRequest, userCertificateNameProblem } from '../../../src/frontend/web/app/utils/pki'

// Review r9 D-1 / D-3: a user certificate is bound to no client PC (400), and a tenant's user certificate names
// members of the tenant's organisation only (every UPN and e-mail is a member's e-mail, 400 otherwise). The issue form
// and the BFF route (both through buildIssueRequest) refuse before the request; the backend stays the authority.

const ID = '11111111-2222-3333-4444-555555555555'
const root = path.resolve(__dirname, '../../..')

describe('buildIssueRequest: a user certificate is not bound to a client PC', () => {
  it('refuses clientPcId for a user certificate, with the backend\'s reason', () => {
    expect(buildIssueRequest({ kind: 'user', email: 'ada@example.com', clientPcId: ID }))
      .toEqual({ problem: 'A user certificate is not bound to a client PC; issue a computer certificate for the client PC.' })
  })

  it('keeps clientPcId for a computer certificate', () => {
    const built = buildIssueRequest({ kind: 'computer', hostname: 'ipc-1', clientPcId: ID })
    expect('request' in built && built.request.clientPcId).toBe(ID)
  })
})

describe('userCertificateNameProblem: tenants name their own members', () => {
  const members = ['ada@example.com', 'Nils@Example.com']

  it('accepts members\' e-mails in any case, as UPN or e-mail', () => {
    expect(userCertificateNameProblem({ userPrincipalName: 'ADA@example.com', email: 'nils@example.com' }, members, false)).toBeNull()
  })

  it('names the first name that is not a member\'s e-mail', () => {
    expect(userCertificateNameProblem({ email: 'root@example.com' }, members, false)).toMatch(/'root@example\.com' is not the e-mail of a member of your organisation/)
    expect(userCertificateNameProblem({ userPrincipalName: 'ada@example.com', email: 'x@y.z' }, members, false)).toMatch(/'x@y\.z'/)
  })

  it('fails closed while the member list is unknown', () => {
    expect(userCertificateNameProblem({ email: 'ada@example.com' }, null, false)).toMatch(/could not be loaded/)
  })

  it('does not restrict platform administrators', () => {
    expect(userCertificateNameProblem({ email: 'anyone@example.com' }, null, true)).toBeNull()
  })

  it('leaves an empty form to buildIssueRequest\'s own message', () => {
    expect(userCertificateNameProblem({}, members, false)).toBeNull()
  })
})

describe('issue form uses the member rule', () => {
  const panel = fs.readFileSync(path.join(root, 'src/frontend/web/app/components/pki/IssuedCertificatesPanel.vue'), 'utf-8')

  it('checks user names against the organisation\'s members for tenants, from the candidates list', () => {
    expect(panel).toMatch(/userCertificateNameProblem\(/)
    expect(panel).toMatch(/apiV1<.+?>\('Technician\/candidates'\)/)
    expect(panel).toMatch(/hasPlantWideAccess\(userRole\.value\)/)
    expect(panel).toMatch(/<datalist id="pki-member-emails">/)
  })

  it('keeps the server\'s refusal in the form', () => {
    expect(panel).toMatch(/issueError\.value = fetchErrorMessage\(e, 'The certificate could not be issued\.'\)/)
    expect(panel).toMatch(/v-if="issueError"[^>]*role="alert"/)
  })
})
