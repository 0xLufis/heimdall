import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../utils/authz'
import { pkiBackend, pkiBody, refuse } from '../../utils/pkiBackend'
import { certificatePemProblem, IMPORTABLE_TRUST_SOURCES, normalizeTrustedCa } from '../../../app/utils/pki'

/**
 * Imports CA certificate(s) (one or more PEM blocks) into the trust store as "imported" or "ad". The
 * backend accepts only currently valid CA certificates; re-importing a disabled CA enables it again.
 * Global trust: SystemAdministration and ItAdministration, here and in the backend.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SystemAdministration')
  const { pem, source, notes } = await pkiBody(event)
  refuse(certificatePemProblem(pem, 'The CA certificate PEM'))
  const chosen = source ?? 'imported'
  refuse((IMPORTABLE_TRUST_SOURCES as readonly string[]).includes(chosen) ? null : 'Source must be "imported" or "ad".')
  const rows = await pkiBackend<unknown[]>(event, 'trust-store/import', {
    method: 'POST',
    body: { pem, source: chosen, notes: typeof notes === 'string' && notes.trim() ? notes.trim().slice(0, 1000) : null }
  })
  return (Array.isArray(rows) ? rows : []).map(normalizeTrustedCa)
})
