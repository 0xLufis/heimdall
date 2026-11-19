import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { pkiBackend, pkiBody, pkiRouteId, refuse } from '../../../../utils/pkiBackend'
import { normalizeTrustedCa, trustOrganizationInput } from '../../../../../app/utils/pki'

/**
 * Binds an external (AD or imported) CA of the trust store to an organisation (`organizationId`), or makes it a
 * platform CA again (null / empty): its certificates then authenticate and map only inside that organisation.
 * Global trust: SystemAdministration and ItAdministration, here and in the backend (`PUT
 * certificatemanagement/trust-store/{id}/organization`, audited). The backend's refusals pass through: 400 for a
 * Heimdall CA or an unknown organisation, 404 for an unknown row.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SystemAdministration')
  const id = pkiRouteId(event)
  const { organizationId, problem } = trustOrganizationInput((await pkiBody(event)).organizationId)
  refuse(problem)
  return normalizeTrustedCa(await pkiBackend(event, `trust-store/${id}/organization`, { method: 'PUT', body: { organizationId } }))
})
