import { defineEventHandler } from 'h3'
import { pkiBackend, pkiBody, refuse } from '../../utils/pkiBackend'
import { certificatePemProblem } from '../../../app/utils/pki'

/**
 * Validates a certificate against the trust store (chain, validity, revocation) and shows the
 * ClientPc / user it maps to. ItAdministration.
 */
export default defineEventHandler(async (event) => {
  const { certificatePem, chainPem } = await pkiBody(event)
  refuse(certificatePemProblem(certificatePem))
  if (chainPem) refuse(certificatePemProblem(chainPem, 'The chain'))
  return pkiBackend(event, 'validate', { method: 'POST', body: { certificatePem, chainPem: chainPem || null } })
})
