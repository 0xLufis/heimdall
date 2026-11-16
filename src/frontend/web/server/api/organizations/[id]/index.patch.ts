import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { eq } from 'drizzle-orm'
import { useDb } from '../../../utils/db'
import * as hbSchema from '../../../database/drizzle/schema'
import { saveOrganizationTimeZone } from '../../../utils/organizationTimeZone'
import { assertOrganizationAction, memberRoleOf, requireOrganization, requireOrganizationActor } from '../../../utils/organizationAccess'

/**
 * Changes an organization: its name and / or its IANA time zone (`{ name?, timeZone? }`). Heimdall
 * administrators and the plant director: any organization; other managers: their own. The time zone
 * is stored by the backend (`PUT /api/v1/organization/{id}/settings`), which checks the same right.
 */
export default defineEventHandler(async (event) => {
  const caller = await requireOrganizationActor(event)
  const organization = await requireOrganization(getRouterParam(event, 'id'))
  assertOrganizationAction(caller, 'update', { actorMemberRole: await memberRoleOf(caller.id, organization.id) })

  const body = await readBody(event).catch(() => ({}))
  const hasName = body?.name !== undefined
  const hasTimeZone = body?.timeZone !== undefined
  const name = typeof body?.name === 'string' ? body.name.trim() : ''
  if (!hasName && !hasTimeZone) throw createError({ statusCode: 400, statusMessage: 'Nothing to change: send a name or a timeZone.' })
  if (hasName && !name) throw createError({ statusCode: 400, statusMessage: 'An organization name is required.' })

  // Validate and store the zone first: a refused zone must not leave a half-applied change.
  const settings = hasTimeZone ? await saveOrganizationTimeZone(event, organization.id, body.timeZone) : null

  if (hasName) {
    // The slug is the organization's stable identifier (AD OU matching, links); a rename keeps it.
    await useDb().update(hbSchema.organization).set({ name }).where(eq(hbSchema.organization.id, organization.id))
  }
  return {
    success: true,
    organization: { ...organization, ...(hasName ? { name } : {}), ...(settings ? { timeZone: settings.timeZone } : {}) }
  }
})
