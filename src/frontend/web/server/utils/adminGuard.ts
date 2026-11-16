import { APIError, createAuthMiddleware, getSessionFromCtx } from 'better-auth/api'
import { canAdministerUser, canGrantRole, canManageOrganizations, isKnownRole, normalizeRole, roleSatisfies, splitRoles } from '../../shared/roles'
import { mayAdministerUsers, userAdministrationNeedsDelegation, type AdminRoleDelegation } from '../../app/utils/adminRoleDelegation'
import { fetchAdminRoleDelegation } from './adminRoleDelegation'
import { mayInviteUsers } from './invitationRules'

/**
 * Privilege-escalation guard for Better-Auth's admin endpoints (`/api/auth/admin/*`).
 *
 * Better-Auth only asks "is the caller a user administrator?". Every user administrator
 * (system_admin, heimdall_admin, admin, engineering_admin) could therefore set anyone's role -
 * including their own - to `system_admin`, reset a system administrator's password, or read a more
 * privileged user's session tokens. The rules below close that:
 *
 *   1. Nobody changes their own role.
 *   2. A role can only be granted below the caller's own rank (`canGrantRole`), and it must be one
 *      single role the backend knows. Only system / Heimdall administrators grant at their own
 *      rank, so an engineering administrator cannot grant `it_admin` (a lateral grant).
 *   3. Any action on another user requires the user to rank below the caller, or at the caller's
 *      rank for system / Heimdall administrators (`canAdministerUser`).
 *   4. Engineering administrators administer users only while the Admin Role Delegation switch
 *      `allowEngineeringAdminUserCreation` is on (off by default).
 *
 * Ranks are defined in `app/utils/roles.ts` (system_admin > platform admins > IT/engineering
 * administration > everyone else). Identity Studio's writes go through the same function
 * (`studioWriteGuard.ts`).
 */

export interface AdminActionInput {
  /** Endpoint path, e.g. `/admin/set-role`. */
  path: string
  actorId: string
  actorRole: unknown
  /** User the action targets, when it targets one. */
  targetId?: string | null
  targetRole?: unknown
  /** Role(s) the request wants to assign, when it assigns any. */
  requestedRole?: unknown
}

/** Returns the reason the action must be refused, or `null` when it is allowed. */
export function evaluateAdminAction(input: AdminActionInput): string | null {
  if (input.requestedRole !== undefined) {
    const requested = splitRoles(input.requestedRole)
    if (requested.length !== 1 || !isKnownRole(requested[0])) {
      return 'A user must be assigned exactly one known Heimdall role.'
    }
    if (input.targetId && input.targetId === input.actorId) {
      return 'You cannot change your own role.'
    }
    if (!canGrantRole(input.actorRole, requested[0])) {
      return `Your role may not grant the '${requested[0]}' role: only roles below your own privilege level.`
    }
  }

  if (input.targetId && input.targetId !== input.actorId && !canAdministerUser(input.actorRole, input.targetRole)) {
    return 'You can only administer users below your own privilege level.'
  }

  return null
}

/** Admin-plugin endpoints that only read or end the caller's own impersonation: never gated. */
const UNGATED_ADMIN_PATHS = new Set(['/admin/has-permission', '/admin/list-users', '/admin/stop-impersonating'])

/**
 * The "Engineering Admin Main App User Creation" switch (`allowEngineeringAdminUserCreation`, off by
 * default): user administrators below the platform administrators (`engineering_admin`) create and
 * administer accounts only while it is on - the same rule the UI's `canManageUsers` shows. Returns
 * the refusal, or `null`.
 */
export function evaluateUserAdministrationDelegation(path: string, actorRole: unknown, delegation: AdminRoleDelegation): string | null {
  if (!path.startsWith('/admin/') || UNGATED_ADMIN_PATHS.has(path)) return null
  if (!userAdministrationNeedsDelegation(actorRole) || mayAdministerUsers(actorRole, delegation)) return null
  return 'User administration by engineering administrators is switched off (System Settings: Admin Role Delegation).'
}

function bodyOf(ctx: any): Record<string, any> {
  return ctx?.body && typeof ctx.body === 'object' ? ctx.body : {}
}

/**
 * Better-Auth organization-plugin endpoints that change an organization. The plugin only checks the
 * caller's role inside that organization; Heimdall additionally requires the OrganizationManagement
 * right (role or explicit grant). The UI uses the BFF routes under /api/organizations, which apply
 * the full policy (server/utils/organizationAccess.ts).
 */
export const ORGANIZATION_MUTATION_PATHS = [
  '/organization/create',
  '/organization/update',
  '/organization/delete',
  '/organization/invite-member',
  '/organization/cancel-invitation',
  '/organization/add-member',
  '/organization/remove-member',
  '/organization/update-member-role'
]

/** Returns the reason a plugin organization mutation must be refused, or `null`. */
export function evaluateOrganizationPluginCall(path: string, actorRole: unknown, actorPermissions: unknown): string | null {
  if (!ORGANIZATION_MUTATION_PATHS.includes(path)) return null
  if (!canManageOrganizations(actorRole, actorPermissions)) return 'Managing organizations requires the OrganizationManagement right.'
  // Inviting is account management, which the plant director does not hold (invitationRules.ts).
  if (path === '/organization/invite-member' && !mayInviteUsers(actorRole, actorPermissions)) {
    return 'The plant director does not manage accounts: invitations are issued by organisation managers and platform administrators.'
  }
  return null
}

/**
 * The per-user permission grants (`auth.user.permissions`) are not an input of any Better-Auth
 * endpoint (`input: false`), but the admin plugin's create-user / update-user write arbitrary
 * fields. Only holders of the OrganizationManagement right by role may grant through them - the same
 * rule as PUT /api/users/:id/permissions.
 */
function permissionsRefusal(path: string, actorRole: unknown, body: Record<string, any>): string | null {
  const data = body.data && typeof body.data === 'object' ? body.data : {}
  const touches = (path === '/admin/update-user' || path === '/admin/create-user') &&
    (Object.prototype.hasOwnProperty.call(data, 'permissions') || Object.prototype.hasOwnProperty.call(body, 'permissions'))
  if (!touches) return null
  return roleSatisfies(actorRole, 'OrganizationManagement')
    ? null
    : 'Only Heimdall administrators and managers may grant permissions.'
}

/** `hooks.before` middleware enforcing {@link evaluateAdminAction} on the admin endpoints. */
export const adminEscalationGuard = createAuthMiddleware(async (ctx: any) => {
  const path: string = ctx?.path || ''
  if (!path.startsWith('/admin/') && !ORGANIZATION_MUTATION_PATHS.includes(path)) return

  const session = await getSessionFromCtx(ctx)
  // Unauthenticated calls are rejected by the endpoint itself.
  if (!session?.user) return

  if (!path.startsWith('/admin/')) {
    const refusal = evaluateOrganizationPluginCall(path, normalizeRole((session.user as any).role), (session.user as any).permissions)
    if (refusal) throw new APIError('FORBIDDEN', { message: refusal })
    return
  }

  const actorRole = normalizeRole((session.user as any).role)
  // Only engineering administrators depend on the switch, so only their calls read it.
  if (!UNGATED_ADMIN_PATHS.has(path) && userAdministrationNeedsDelegation(actorRole)) {
    // Read as the caller (bearer + active organisation), like every BFF -> backend call.
    const headers: Record<string, string> = { Authorization: `Bearer ${session.session.token}` }
    const orgId = (session.session as any)?.activeOrganizationId
    if (orgId) headers['X-Organization-Id'] = orgId
    const delegationRefusal = evaluateUserAdministrationDelegation(path, actorRole, await fetchAdminRoleDelegation(headers))
    if (delegationRefusal) throw new APIError('FORBIDDEN', { message: delegationRefusal })
  }

  const body = bodyOf(ctx)
  const grantRefusal = permissionsRefusal(path, actorRole, body)
  if (grantRefusal) throw new APIError('FORBIDDEN', { message: grantRefusal })
  let targetId: string | null = typeof body.userId === 'string' ? body.userId : null
  let targetRole: unknown

  if (path === '/admin/revoke-user-session' && typeof body.sessionToken === 'string') {
    const found = await ctx.context.internalAdapter.findSession(body.sessionToken)
    targetId = found?.user?.id ?? null
    targetRole = found?.user?.role
  } else if (targetId) {
    const target = await ctx.context.internalAdapter.findUserById(targetId)
    targetRole = (target as any)?.role
  }

  let requestedRole: unknown
  if (path === '/admin/set-role') requestedRole = body.role
  else if (path === '/admin/create-user') requestedRole = body.role ?? body.data?.role
  else if (path === '/admin/update-user' && body.data && Object.prototype.hasOwnProperty.call(body.data, 'role')) requestedRole = body.data.role

  const refusal = evaluateAdminAction({
    path,
    actorId: session.user.id,
    actorRole,
    targetId,
    targetRole,
    requestedRole
  })
  if (refusal) {
    throw new APIError('FORBIDDEN', { message: refusal })
  }
})
