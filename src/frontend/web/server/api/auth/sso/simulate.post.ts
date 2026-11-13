import { defineEventHandler, readBody, createError, appendResponseHeader } from 'h3'
import { randomUUID } from 'node:crypto'
import { eq } from 'drizzle-orm'
import { useDb } from '../../../utils/db'
import * as hbSchema from '../../../database/drizzle/schema'
import { getPlantUsers, getPlantMetadata } from '../../../utils/datasetLoader'
import { syncUserSecurityGroupsToOrganizations } from '../../../utils/securityGroupOrgSync'
import { isSsoSimulationEnabled } from '../../../utils/devMode'
import { auth } from '../../../utils/auth'
import { asFetchError } from '../../../../app/utils/fetchError'

/** Security group of a new simulated user when neither the request nor the plant dataset names one. */
const FALLBACK_SECURITY_GROUP = 'CN=SG-Line01-Controls,OU=AudiLine01,OU=ProductionLines,DC=factory,DC=corp'

/**
 * Development Azure SSO simulation: provisions the directory user (plant dataset or request body),
 * syncs its security groups to organisations, and signs it in with a real Better-Auth session and
 * signed cookie (`ssoSimulationPlugin.ts`), so Better-Auth's own endpoints - admin actions,
 * sign-out - work exactly as after a password or OAuth sign-in. Disabled unless
 * `isSsoSimulationEnabled()` (never under NODE_ENV=production).
 */
export default defineEventHandler(async (event) => {
  if (!isSsoSimulationEnabled()) {
    throw createError({
      statusCode: 403,
      statusMessage: 'Azure SSO simulation is disabled outside explicit development mode.'
    })
  }

  const body = await readBody(event).catch(() => ({}))
  const plantUsers = getPlantUsers()
  const metadata = getPlantMetadata()

  const requestedEmail = (body?.email as string)?.trim().toLowerCase()
  const matchedUser = requestedEmail
    ? plantUsers.find(u => u.email.toLowerCase() === requestedEmail)
    : plantUsers[0] // Default to canonical plant user

  const email = requestedEmail || matchedUser?.email || 'entra.sso.operator@fake-factory.internal'
  let name = body?.name || matchedUser?.name || 'Azure SSO Simulated User'
  let role = body?.role || matchedUser?.primaryRole || 'controls_engineer'
  const tenantId = body?.tenantId || metadata.entraTenantId || '00000000-de70-4e1d-8000-00000000c0de'
  const securityGroupIds = body?.groups || matchedUser?.securityGroupIds || [FALLBACK_SECURITY_GROUP]

  let syncResult: any = null
  let finalUserId = `usr-entra-${randomUUID().slice(0, 8)}`
  let activeOrganizationId: string | undefined

  try {
    const db = useDb()
    const existing = await db.select().from(hbSchema.user).where(eq(hbSchema.user.email, email))

    const current = existing[0]
    if (current) {
      finalUserId = current.id
      // Only overwrite what the caller or the plant dataset actually specified. Falling back to the
      // generic defaults here used to demote existing accounts (e.g. the seeded system_admin) to
      // `controls_engineer`, which tenant-scoped them out of every machine.
      const explicitRole = body?.role || matchedUser?.primaryRole
      const explicitName = body?.name || matchedUser?.name
      role = explicitRole || current.role || role
      name = explicitName || current.name || name
      if (explicitRole || explicitName) {
        await db.update(hbSchema.user)
          .set({ role, name, updatedAt: new Date() })
          .where(eq(hbSchema.user.id, finalUserId))
      }
    } else {
      await db.insert(hbSchema.user).values({
        id: finalUserId,
        name,
        email,
        emailVerified: true,
        role,
        image: `https://api.dicebear.com/7.x/identicon/svg?seed=${encodeURIComponent(name)}`
      })

      await db.insert(hbSchema.account).values({
        id: randomUUID(),
        accountId: `entra-${finalUserId}`,
        providerId: 'microsoft',
        userId: finalUserId
      })
    }

    // Auto-sync directory security groups to organizations
    // The fallback Line01 group is only meant for brand-new sandbox users; applying it to an existing
    // account would silently enrol it in an unrelated organization.
    const hasExplicitGroups = Boolean(body?.groups || matchedUser?.securityGroupIds)
    if (existing.length === 0 || hasExplicitGroups) {
      syncResult = await syncUserSecurityGroupsToOrganizations(finalUserId, securityGroupIds).catch(() => null)
    }

    // Without an active organization the backend receives no OrgId and fails closed (non-admins
    // then see no tenant-owned rows at all), so pin the session to an organization the user is in.
    activeOrganizationId = syncResult?.activeOrganizationId
    if (!activeOrganizationId) {
      const memberships = await db.select().from(hbSchema.member).where(eq(hbSchema.member.userId, finalUserId))
      activeOrganizationId = memberships[0]?.organizationId
    }
  } catch (caught) {
    const err = asFetchError(caught)
    console.warn('[simulateAzureSso] provisioning the simulated user failed:', err?.message || caught)
    throw createError({ statusCode: 503, statusMessage: 'The auth database is unavailable; the SSO simulation needs it.' })
  }

  // A real Better-Auth session: signed, httpOnly cookie that sign-out and /api/auth/admin/* honour.
  const { headers, response: session } = await auth.api.createSimulatedSsoSession({
    body: { userId: finalUserId, ...(activeOrganizationId ? { activeOrganizationId } : {}) },
    returnHeaders: true
  })
  for (const cookie of headers.getSetCookie()) {
    appendResponseHeader(event, 'set-cookie', cookie)
  }

  return {
    success: true,
    provider: 'microsoft',
    tenantId,
    user: {
      id: finalUserId,
      email,
      name,
      role,
      securityGroupIds
    },
    session: {
      expiresAt: new Date(session.expiresAt).toISOString()
    },
    enrolledOrganizations: syncResult?.enrolledOrganizations || []
  }
})
