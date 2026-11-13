import { defineEventHandler } from 'h3'
import { pkiBackend, pkiRouteId } from '../../../../utils/pkiBackend'
import { normalizeIssuedCertificate } from '../../../../../app/utils/pki'
import { pickField } from '../../../../../app/utils/backendTicketFields'

/** Revokes an issued certificate (status Revoked; validation then refuses it). ItAdministration. */
export default defineEventHandler(async (event) => {
  const id = pkiRouteId(event)
  const res = await pkiBackend(event, `${id}/revoke`, { method: 'POST' })
  return normalizeIssuedCertificate(pickField(res, 'certificate', 'Certificate') ?? { id, status: 'Revoked' })
})
