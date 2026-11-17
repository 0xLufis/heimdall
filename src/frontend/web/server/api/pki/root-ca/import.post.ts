import { defineEventHandler } from 'h3'
import { proxyToBackend } from '../../../utils/backendProxy'
import { requirePkiAdmin, requirePkiTrustAdmin } from '../../../utils/pkiBackend'

/**
 * Imports an existing root CA as the Heimdall CA (backend `POST certificatemanagement/root-ca/import`).
 * Global trust: SystemAdministration and ItAdministration, here and in the backend.
 */
export default defineEventHandler(async (event) => {
  await requirePkiTrustAdmin(event)
  await requirePkiAdmin(event)
  return proxyToBackend(event, 'v1/certificatemanagement', 'root-ca/import', 'PKI')
})
