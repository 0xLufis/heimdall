import type { H3Event } from 'h3'
import { createError } from 'h3'
import { requireUser, type AuthorizedUser } from './authz'
import { memberRoleOf } from './organizationAccess'
import { fetchAdminRoleDelegation } from './adminRoleDelegation'
import { backendAuthHeaders } from './backendProxy'
import { findInvitation } from './invitationStore'
import { evaluateInvitationAction } from './invitationRules'
import { userAdministrationNeedsDelegation } from '../../app/utils/adminRoleDelegation'
import { DEFAULT_ROLE } from '../../shared/roles'

/**
 * The signed-in caller, allowed to invite into the organization (401 / 403 otherwise). `grant` is
 * the member role and account role of the invitation being issued; listing and revoking pass none
 * and are checked as the least invitation (member, `user`).
 */
export async function requireInvitationActor(
  event: H3Event,
  organizationId: string,
  grant: { memberRole: string; userRole: string } = { memberRole: 'member', userRole: DEFAULT_ROLE }
): Promise<AuthorizedUser> {
  const caller = await requireUser(event)
  // Only an engineering administrator naming a role above the default depends on the switch. Read
  // as the caller: the Development backend answers anonymous calls as an administrator.
  const delegation = grant.userRole !== DEFAULT_ROLE && userAdministrationNeedsDelegation(caller.role)
    ? await fetchAdminRoleDelegation(await backendAuthHeaders(event))
    : null
  const refusal = evaluateInvitationAction(caller, {
    actorMemberRole: await memberRoleOf(caller.id, organizationId),
    memberRole: grant.memberRole,
    userRole: grant.userRole,
    delegation
  })
  if (refusal) throw createError({ statusCode: 403, statusMessage: `Forbidden: ${refusal}` })
  return caller
}

/** The invitation of that organization, or 404. */
export async function requireInvitation(organizationId: string, invitationId: string | undefined) {
  const invitation = invitationId ? await findInvitation(invitationId) : null
  if (!invitation || invitation.organizationId !== organizationId) {
    throw createError({ statusCode: 404, statusMessage: 'No such invitation in this organization.' })
  }
  return invitation
}
