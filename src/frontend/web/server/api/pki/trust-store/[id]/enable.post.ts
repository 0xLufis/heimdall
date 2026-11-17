import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { pkiBackend, pkiRouteId } from '../../../../utils/pkiBackend'
import { normalizeTrustedCa } from '../../../../../app/utils/pki'

/**
 * Trusts a disabled CA again (a superseded Heimdall CA comes back as Superseded). Global trust:
 * SystemAdministration and ItAdministration, here and in the backend.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SystemAdministration')
  const id = pkiRouteId(event)
  return normalizeTrustedCa(await pkiBackend(event, `trust-store/${id}/enable`, { method: 'POST' }))
})
