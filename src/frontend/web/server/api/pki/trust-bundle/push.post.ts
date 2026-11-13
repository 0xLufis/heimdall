import { createError, defineEventHandler } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'
import { pkiBody } from '../../../utils/pkiBackend'
import { splitRoles } from '../../../../app/utils/roles'
import { describeTrustBundlePush, trustBundleProblem, trustBundlePushBody } from '../../../../app/utils/agentTrustBundle'
import type { MasterPolicyPushScope } from '../../../../app/utils/masterPolicyPush'

/**
 * Pushes the current trust bundle to the agents of the active organisation (or, for a system
 * administrator who asks for it, of every organisation) as a signed configuration change that sets
 * only `TrustedCaCertificatesPem`. The bundle is read from the backend at push time, never taken
 * from the request. Uses the backend's signed SET_MASTER_POLICY fan-out
 * (`systemsettings/push-agent-master-policy`, policy SystemAdministration).
 */
export default defineEventHandler(async (event) => {
  const user = await requirePolicy(event, 'SystemAdministration')
  const { allOrganizations } = await pkiBody(event)
  if (allOrganizations === true && !splitRoles(user.role).includes('system_admin')) {
    throw createError({ statusCode: 403, statusMessage: 'Forbidden: only a system administrator may push to every organisation.' })
  }
  const scope: MasterPolicyPushScope = allOrganizations === true ? { kind: 'all-organizations' } : { kind: 'active-organization' }

  const pem = await backendFetch<string>(event, 'certificatemanagement/trust-bundle', { responseType: 'text' })
  const problem = trustBundleProblem(pem)
  if (problem) throw createError({ statusCode: 409, statusMessage: `The trust store has no CA certificate to push (${problem})` })

  const res = await backendFetch<{ dispatchedCount?: number; skippedCount?: number }>(event, 'systemsettings/push-agent-master-policy', {
    method: 'POST',
    body: trustBundlePushBody(pem, scope)
  })
  return { ...res, message: describeTrustBundlePush(res, scope, pem) }
})
