import { createError, defineEventHandler } from 'h3'
import { pkiBackend, pkiBody, requirePkiAdmin } from '../../../utils/pkiBackend'
import { isPlatformAdminRole } from '../../../../app/utils/roles'
import { describeTrustBundlePush, trustBundlePushRequest, type TrustBundlePushResult } from '../../../../app/utils/agentTrustBundle'

/**
 * Queues the current trust bundle for agents through the backend's dedicated
 * `POST certificatemanagement/trust-bundle/push` (signed SET_MASTER_POLICY carrying only
 * `TrustedCaCertificatesPem`; the backend reads the bundle itself). ItAdministration: tenant IT
 * administrators reach their own organisation's agents; platform administrators may name
 * `organizationId` or `allOrganizations: true`. 503 without command signing, 409 for an empty trust
 * store (passed on). Trust-store changes push automatically; this is the manual re-push.
 */
export default defineEventHandler(async (event) => {
  const user = await requirePkiAdmin(event)
  const body = await pkiBody(event)
  const allOrganizations = body.allOrganizations === true
  const organizationId = typeof body.organizationId === 'string' ? body.organizationId : null
  if ((allOrganizations || organizationId) && !isPlatformAdminRole(user.role)) {
    throw createError({ statusCode: 403, statusMessage: "Forbidden: only platform administrators push to other organisations' agents." })
  }
  const res = await pkiBackend<TrustBundlePushResult>(event, 'trust-bundle/push', { method: 'POST', body: trustBundlePushRequest({ allOrganizations, organizationId }) })
  return { ...res, message: describeTrustBundlePush(res, allOrganizations) }
})
