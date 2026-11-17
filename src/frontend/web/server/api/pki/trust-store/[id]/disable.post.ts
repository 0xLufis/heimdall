import { defineEventHandler } from 'h3'
import { pkiBackend, pkiRouteId, requirePkiTrustAdmin } from '../../../../utils/pkiBackend'
import { normalizeTrustedCa } from '../../../../../app/utils/pki'

/**
 * Stops trusting a CA (certificates chaining only to it no longer validate). The row stays for the
 * audit trail (`DELETE /api/pki/trust-store/{id}` removes it). Global trust: SystemAdministration and
 * ItAdministration, here and in the backend.
 */
export default defineEventHandler(async (event) => {
  await requirePkiTrustAdmin(event)
  const id = pkiRouteId(event)
  return normalizeTrustedCa(await pkiBackend(event, `trust-store/${id}/disable`, { method: 'POST' }))
})
