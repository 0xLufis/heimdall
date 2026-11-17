import { defineEventHandler } from 'h3'
import { pkiBackend, pkiRouteId, requirePkiTrustAdmin } from '../../../utils/pkiBackend'

/**
 * Removes a CA from the trust store (global trust: SystemAdministration here and in the backend, on
 * top of ItAdministration). 409 for the active Heimdall CA (replace it first). Certificates chaining
 * only to it stop validating; the backend pushes the new bundle to agents.
 */
export default defineEventHandler(async (event) => {
  await requirePkiTrustAdmin(event)
  const id = pkiRouteId(event)
  await pkiBackend(event, `trust-store/${id}`, { method: 'DELETE' })
  return { success: true, deletedId: id }
})
