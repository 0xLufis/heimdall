import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { pkiBackend, pkiRouteId } from '../../../../utils/pkiBackend'
import { normalizeTrustedCa } from '../../../../../app/utils/pki'

/**
 * Stops trusting a CA (certificates chaining only to it no longer validate). The row stays for the
 * audit trail (`DELETE /api/pki/trust-store/{id}` removes it). Global trust: SystemAdministration and
 * ItAdministration, here and in the backend.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SystemAdministration')
  const id = pkiRouteId(event)
  return normalizeTrustedCa(await pkiBackend(event, `trust-store/${id}/disable`, { method: 'POST' }))
})
