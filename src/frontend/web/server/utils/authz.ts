import type { H3Event } from 'h3'
import { createError } from 'h3'
import { getAuthenticatedUser } from './authHelper'
import { DEFAULT_ROLE, IT_ADMIN_DELEGABLE_ROLES, normalizeRole, roleSatisfies, splitPermissions, splitRoles, type PolicyName } from '../../app/utils/roles'
import { actsAsItAdmin } from '../../app/utils/adminRoleDelegation'
import { fetchAdminRoleDelegation } from './adminRoleDelegation'
import { backendAuthHeaders } from './backendProxy'

/**
 * Role-based authorization for BFF routes that act on Nitro's own data (the `auth` schema and the
 * in-process stores) and therefore never pass through a backend `[Authorize(Policy = ...)]`.
 *
 * The caller's role comes from the session only (`getAuthenticatedUser`: Better-Auth session, or a
 * development SSO-simulation session) - never from the request body, query, a client cookie or the
 * backend's `auth/me` (which answers as a full-privilege dev administrator for unknown tokens in
 * Development). It is checked against the same role sets the backend policies use
 * (`app/utils/roles.ts`), so "who may do this" has one answer on both sides.
 *
 * `ItAdministration` also honours the AdminRoleDelegation system setting like the backend's claims
 * transformer (DynamicSecurityGroupClaimsTransformer): while `heimdallAdminIsPseudoItAdmin` is on,
 * `heimdall_admin` / `admin` act as IT administrators. The setting is read from the backend as the
 * caller (fails closed), and only for those roles.
 */

export interface AuthorizedUser {
  id: string
  name?: string
  email?: string
  role: string
  /** Explicit per-user permission grants (`auth.user.permissions`), e.g. `organizations.manage`. */
  permissions: string[]
}

/** Resolves the signed-in caller or throws 401. */
export async function requireUser(event: H3Event): Promise<AuthorizedUser> {
  const user = await getAuthenticatedUser(event, true)
  return {
    id: String(user.id),
    name: user.name ?? undefined,
    email: user.email ?? undefined,
    role: normalizeRole(user.role) || DEFAULT_ROLE,
    permissions: splitPermissions(user.permissions)
  }
}

/**
 * The signed-in caller, for routes that act on the caller's own data (MFA, personal API keys). A
 * `userId` from the body or query is accepted only when it names that same account (403
 * otherwise), so nobody acts on another account by naming it.
 */
export async function requireSelf(event: H3Event, requestedUserId?: unknown, what = 'this'): Promise<AuthorizedUser> {
  const user = await requireUser(event)
  if (requestedUserId !== undefined && requestedUserId !== null && requestedUserId !== '' && String(requestedUserId) !== user.id) {
    throw createError({ statusCode: 403, statusMessage: `Forbidden: ${what} can only be managed for your own account.` })
  }
  return user
}

/**
 * 401 unless signed in; 403 unless the caller's role is accepted by the named backend policy.
 * Role-only: the OrganizationManagement policy is also met by an explicit grant, so organization
 * routes use `canManageOrganizations` (server/utils/organizationAccess.ts) instead.
 */
export async function requirePolicy(event: H3Event, policy: PolicyName): Promise<AuthorizedUser> {
  const user = await requireUser(event)
  if (roleSatisfies(user.role, policy)) return user
  if (policy === 'ItAdministration' && await isDelegatedItAdmin(event, user.role)) return user
  throw createError({
    statusCode: 403,
    statusMessage: `Forbidden: this action requires the ${policy} policy.`
  })
}

/** True when the AdminRoleDelegation setting currently makes this Heimdall administrator an IT administrator. */
async function isDelegatedItAdmin(event: H3Event, role: string): Promise<boolean> {
  if (!splitRoles(role).some(r => (IT_ADMIN_DELEGABLE_ROLES as readonly string[]).includes(r))) return false
  const delegation = await fetchAdminRoleDelegation(await backendAuthHeaders(event))
  return actsAsItAdmin(role, delegation)
}
