import { defineEventHandler } from 'h3'
import { pkiBackend, pkiRouteId, requirePkiTrustAdmin } from '../../../../utils/pkiBackend'
import { normalizeTrustedCa } from '../../../../../app/utils/pki'

/**
 * Trusts a disabled CA again (a superseded Heimdall CA comes back as Superseded). Global trust:
 * SystemAdministration and ItAdministration, here and in the backend.
 */
export default defineEventHandler(async (event) => {
  await requirePkiTrustAdmin(event)
  const id = pkiRouteId(event)
  return normalizeTrustedCa(await pkiBackend(event, `trust-store/${id}/enable`, { method: 'POST' }))
})
