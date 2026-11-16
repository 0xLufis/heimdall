import { defineEventHandler, getRouterParam } from 'h3'
import { requireUser } from '../../../../utils/authz'
import { requireOrganization } from '../../../../utils/organizationAccess'
import { requireInvitationActor } from '../../../../utils/invitationAccess'
import { listInvitations } from '../../../../utils/invitationStore'

/**
 * Invitations of the organization, newest first, for those who may invite into it: address, member
 * role, account role, status, expiry and inviter. Link tokens are never listed.
 */
export default defineEventHandler(async (event) => {
  await requireUser(event) // 401 before anything about the organization is told
  const organization = await requireOrganization(getRouterParam(event, 'id'))
  await requireInvitationActor(event, organization.id)
  return { invitations: await listInvitations(organization.id) }
})
