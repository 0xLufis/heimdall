import { defineEventHandler } from 'h3'
import { pkiBackend, pkiRouteId } from '../../../../utils/pkiBackend'
import { normalizeTrustedCa } from '../../../../../app/utils/pki'

/**
 * Stops trusting a CA (certificates chaining only to it no longer validate). The row stays for the
 * audit trail (`DELETE /api/pki/trust-store/{id}` removes it). ItAdministration.
 */
export default defineEventHandler(async (event) => {
  const id = pkiRouteId(event)
  return normalizeTrustedCa(await pkiBackend(event, `trust-store/${id}/disable`, { method: 'POST' }))
})
