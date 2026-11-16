import { defineEventHandler, getRouterParam, createError } from 'h3'
import { requireUser } from '../../../../../utils/authz'
import { requireOrganization } from '../../../../../utils/organizationAccess'
import { requireInvitation, requireInvitationActor } from '../../../../../utils/invitationAccess'
import { publicInvitation, reissueInvitation } from '../../../../../utils/invitationStore'
import { DEFAULT_ROLE } from '../../../../../../shared/roles'

/**
 * "Send again": gives a pending (or expired) invitation a new one-time link token and a fresh
 * lifetime; the previous link stops working. The caller must be allowed to issue this invitation
 * themselves (same member role and account role rules as creating it). 409 when it was already
 * used or withdrawn.
 */
export default defineEventHandler(async (event) => {
  await requireUser(event) // 401 before anything about the organization is told
  const organization = await requireOrganization(getRouterParam(event, 'id'))
  const invitation = await requireInvitation(organization.id, getRouterParam(event, 'invitationId'))
  await requireInvitationActor(event, organization.id, { memberRole: invitation.role || 'member', userRole: invitation.userRole || DEFAULT_ROLE })
  const reissued = await reissueInvitation(invitation.id)
  if (!reissued) throw createError({ statusCode: 409, statusMessage: `The invitation for ${invitation.email} is no longer pending.` })
  return { success: true, invitation: publicInvitation(reissued.invitation), token: reissued.token }
})
