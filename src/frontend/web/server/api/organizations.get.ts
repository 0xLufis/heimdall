import { defineEventHandler, createError } from 'h3'
import { count, eq, inArray } from 'drizzle-orm'
import { useDb } from '../utils/db'
import * as hbSchema from '../database/drizzle/schema'
import { getPlantActiveDirectoryOUs } from '../utils/datasetLoader'
import { requireUser } from '../utils/authz'
import { DEFAULT_ROLE, canManageOrganizations, hasPlantWideAccess, isOrganizationAdminRole } from '../../shared/roles'
import { evaluateOrganizationAction } from '../utils/organizationRules'
import { evaluateInvitationAction } from '../utils/invitationRules'
import { asFetchError } from '../../app/utils/fetchError'
import { organizationTimeZones } from '../utils/organizationTimeZone'
import { DEFAULT_TIME_ZONE } from '../../shared/timeZones'

export interface EnrichedOrganization {
  id: string
  /** IANA time zone of the plant; `UTC` by default. */
  timeZone?: string
  name: string
  slug: string
  description?: string
  createdAt?: string
  memberCount?: number
  ouPath?: string
  vlanId?: string
  vlanName?: string
  [key: string]: any
}

export interface OrganizationsResponse {
  success: boolean
  /** The caller may create organizations (OrganizationManagement policy). */
  canCreate?: boolean
  organizations: EnrichedOrganization[]
}

/**
 * Organization directory with real member counts, read from Better-Auth's `auth.organization`.
 *
 * Requires a signed-in caller. Holders of the backend's PlantWideAccess policy (platform administrators and the plant director)
 * see every organization; everyone else only the organizations they are a member of. Each entry
 * says whether the caller may manage / delete it (OrganizationManagement policy). It used to be
 * anonymous, and when the backend was unreachable it answered with the demo plant dataset and an
 * invented member count.
 */
export default defineEventHandler(async (event): Promise<OrganizationsResponse> => {
  const user = await requireUser(event)

  let ous: any[] = []
  try {
    ous = getPlantActiveDirectoryOUs()
  } catch {
    // The plant dataset is optional: organisations are listed without OU details.
  }

  function findMatchingOu(name: string, slug: string) {
    if (!ous || ous.length === 0) return undefined
    const cleanSlug = slug.toLowerCase().replace('org-', '').replace(/[^a-z0-9]/g, '')
    const cleanName = name.toLowerCase().replace(/[^a-z0-9]/g, '')
    return ous.find((ou) => {
      const ouNameClean = ou.name.toLowerCase().replace(/[^a-z0-9]/g, '')
      const ouPathClean = ou.ouPath.toLowerCase().replace(/[^a-z0-9]/g, '')
      return ouNameClean.includes(cleanSlug) || cleanName.includes(ouNameClean) || ouPathClean.includes(cleanSlug)
    })
  }

  try {
    const db = useDb()

    const canCreate = canManageOrganizations(user.role, user.permissions)
    const memberships = await db
      .select({ organizationId: hbSchema.member.organizationId, role: hbSchema.member.role })
      .from(hbSchema.member)
      .where(eq(hbSchema.member.userId, user.id))
    const myRole = new Map(memberships.map(m => [m.organizationId, m.role]))

    let visibleIds: string[] | null = null
    if (!hasPlantWideAccess(user.role) && !isOrganizationAdminRole(user.role)) {
      visibleIds = [...myRole.keys()]
      if (visibleIds.length === 0) return { success: true, canCreate, organizations: [] }
    }

    const orgQuery = db
      .select({
        id: hbSchema.organization.id,
        name: hbSchema.organization.name,
        slug: hbSchema.organization.slug,
        createdAt: hbSchema.organization.createdAt
      })
      .from(hbSchema.organization)
    const [orgs, memberCounts, timeZones] = await Promise.all([
      visibleIds ? orgQuery.where(inArray(hbSchema.organization.id, visibleIds)) : orgQuery,
      db
        .select({ organizationId: hbSchema.member.organizationId, members: count() })
        .from(hbSchema.member)
        .groupBy(hbSchema.member.organizationId),
      // Stored by the backend (organization_settings); UTC for an organisation without a setting.
      organizationTimeZones(event)
    ])

    const countByOrg = new Map(memberCounts.map(m => [m.organizationId, Number(m.members)]))
    const organizations = orgs
      .map((o) => {
        const slug = o.slug || o.id
        const matched = findMatchingOu(o.name, slug)
        return {
          id: o.id,
          name: o.name,
          slug,
          createdAt: o.createdAt ? new Date(o.createdAt).toISOString() : undefined,
          memberCount: countByOrg.get(o.id) ?? 0,
          timeZone: timeZones.get(o.id) ?? DEFAULT_TIME_ZONE,
          // What the caller may do here (same rules as the /api/organizations/* mutation routes).
          canManage: evaluateOrganizationAction(user, 'update', { actorMemberRole: myRole.get(o.id) }) === null,
          canDelete: evaluateOrganizationAction(user, 'delete', { actorMemberRole: myRole.get(o.id) }) === null,
          // Inviting creates accounts: organisation managers and platform administrators, not the plant director.
          canInvite: evaluateInvitationAction(user, { actorMemberRole: myRole.get(o.id), memberRole: 'member', userRole: DEFAULT_ROLE }) === null,
          ouPath: matched?.ouPath,
          vlanId: matched?.vlanId,
          vlanName: matched?.vlanName
        }
      })
      .sort((a, b) => a.name.localeCompare(b.name))

    return { success: true, canCreate, organizations }
  } catch (caught) {
    const err = asFetchError(caught)
    console.warn('[organizations] Failed to read organizations:', err?.message || caught)
    throw createError({ statusCode: 503, statusMessage: 'The organization directory is currently unavailable.' })
  }
})
