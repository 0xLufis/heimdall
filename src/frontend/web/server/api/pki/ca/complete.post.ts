import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { pkiBackend, pkiBody, refuse } from '../../../utils/pkiBackend'
import { certificatePemProblem, normalizeIssuedCertificate } from '../../../../app/utils/pki'

/**
 * Subordinate CA, step 2: imports the CA-signed certificate and its chain (up to the root). The
 * backend checks the key, the CA flag and the chain, adds the chain to the trust store ("ad") and
 * makes the new CA the active issuer. Global trust: SystemAdministration and ItAdministration, here and
 * in the backend.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SystemAdministration')
  const { certificatePem, chainPem } = await pkiBody(event)
  refuse(certificatePemProblem(certificatePem, 'The signed certificate'))
  if (chainPem) refuse(certificatePemProblem(chainPem, 'The chain'))
  const ca = await pkiBackend(event, 'root-ca/subordinate/complete', { method: 'POST', body: { certificatePem, chainPem: chainPem || null } })
  return normalizeIssuedCertificate(ca)
})
