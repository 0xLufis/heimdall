import { defineEventHandler } from 'h3'
import { pkiBackend, pkiRouteId } from '../../../../utils/pkiBackend'
import { normalizeTrustedCa } from '../../../../../app/utils/pki'

/** Trusts a disabled CA again (a superseded Heimdall CA comes back as Superseded). ItAdministration. */
export default defineEventHandler(async (event) => {
  const id = pkiRouteId(event)
  return normalizeTrustedCa(await pkiBackend(event, `trust-store/${id}/enable`, { method: 'POST' }))
})
