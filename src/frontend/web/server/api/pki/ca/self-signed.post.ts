import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { pkiBackend, pkiBody, refuse } from '../../../utils/pkiBackend'
import { normalizeIssuedCertificate, subjectProblem } from '../../../../app/utils/pki'

/**
 * Creates a new self-signed Heimdall root CA; the previous Heimdall CA stays trusted (Superseded), so
 * certificates it issued keep validating. Global trust: SystemAdministration and ItAdministration, here
 * and in the backend.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SystemAdministration')
  const { subject } = await pkiBody(event)
  refuse(subjectProblem(subject))
  const ca = await pkiBackend(event, 'root-ca/self-signed', { method: 'POST', body: { subject: subject?.trim() || null } })
  return normalizeIssuedCertificate(ca)
})
