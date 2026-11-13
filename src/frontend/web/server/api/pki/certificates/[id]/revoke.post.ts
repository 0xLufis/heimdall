import { defineEventHandler, createError } from 'h3'
import { pkiBackend, pkiBody, pkiRouteId } from '../../../../utils/pkiBackend'
import { normalizeIssuedCertificate, normalizeRevocationReason } from '../../../../../app/utils/pki'
import { pickField } from '../../../../../app/utils/backendTicketFields'

/**
 * Revokes an issued certificate (status Revoked; validation, the CRL and OCSP then refuse it) with an
 * optional RFC 5280 `{ reason }` (`KeyCompromise`, `Superseded` ...; unknown names are 400). ItAdministration.
 */
export default defineEventHandler(async (event) => {
  const id = pkiRouteId(event)
  const body = await pkiBody(event)
  let reason: string | undefined
  if (body.reason !== undefined && body.reason !== null && body.reason !== '') {
    reason = normalizeRevocationReason(body.reason) ?? undefined
    if (!reason) throw createError({ statusCode: 400, statusMessage: `Unknown revocation reason '${String(body.reason)}'.` })
  }
  const res = await pkiBackend(event, `${id}/revoke`, { method: 'POST', body: reason ? { reason } : {} })
  return normalizeIssuedCertificate(pickField(res, 'certificate', 'Certificate') ?? { id, status: 'Revoked', revocationReason: reason ?? 'Unspecified' })
})
