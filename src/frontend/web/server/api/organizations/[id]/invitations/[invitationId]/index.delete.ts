import { defineEventHandler, getRouterParam, createError } from 'h3'
import { requireUser } from '../../../../../utils/authz'
import { requireOrganization } from '../../../../../utils/organizationAccess'
import { requireInvitation, requireInvitationActor } from '../../../../../utils/invitationAccess'
import { revokeInvitation } from '../../../../../utils/invitationStore'

/** Withdraws a pending invitation: its link stops working. 409 when it is not pending any more. */
export default defineEventHandler(async (event) => {
  await requireUser(event) // 401 before anything about the organization is told
  const organization = await requireOrganization(getRouterParam(event, 'id'))
  await requireInvitationActor(event, organization.id)
  const invitation = await requireInvitation(organization.id, getRouterParam(event, 'invitationId'))
  if (!await revokeInvitation(invitation.id)) {
    throw createError({ statusCode: 409, statusMessage: `The invitation for ${invitation.email} is no longer pending.` })
  }
  return { success: true }
})
