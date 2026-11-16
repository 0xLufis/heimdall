import { defineEventHandler, getRouterParam } from 'h3'
import { requireOrganization, requireOrganizationActor } from '../../../utils/organizationAccess'
import { organizationSettings } from '../../../utils/organizationTimeZone'

/**
 * Settings of an organization: `{ organizationId, timeZone, isDefault, utcOffsetMinutes, updatedAt, updatedBy }`.
 * The backend answers for members of the organization and holders of PlantWideAccess (403 otherwise).
 * Change the zone with `PATCH /api/organizations/:id` (`{ timeZone }`).
 */
export default defineEventHandler(async (event) => {
  await requireOrganizationActor(event)
  const organization = await requireOrganization(getRouterParam(event, 'id'))
  return organizationSettings(event, organization.id)
})
