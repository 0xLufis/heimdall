import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { pkiBackend, pkiBody, refuse } from '../../../utils/pkiBackend'
import { normalizeSubordinateCsr, subjectProblem } from '../../../../app/utils/pki'

/**
 * Subordinate CA, step 1: the backend generates the Heimdall CA key (kept server-side) and returns a
 * PKCS#10 CSR for an AD / enterprise CA to sign (SubCA template). Replaces an earlier pending request.
 * Global trust: SystemAdministration and ItAdministration, here and in the backend.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SystemAdministration')
  const { subject } = await pkiBody(event)
  refuse(subjectProblem(subject))
  return normalizeSubordinateCsr(await pkiBackend(event, 'root-ca/subordinate/csr', { method: 'POST', body: { subject: subject?.trim() || null } }))
})
