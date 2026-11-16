import { defineEventHandler, getRouterParam, createError, setResponseHeader } from 'h3'
import { eq } from 'drizzle-orm'
import { useDb } from '../../utils/db'
import * as hbSchema from '../../database/drizzle/schema'
import { findInvitationByToken } from '../../utils/invitationStore'
import { INVITATION_USE_MESSAGES, evaluateInvitationUse, invitationUserRole, type InvitationRecord } from '../../utils/invitationRules'
import { roleLabel } from '../../../shared/roles'

/**
 * What the sign-up page shows for an invitation link, before any account exists (public route: the
 * 256-bit token is the credential). Answers the invited address, the organization and the roles;
 * 404 for an unknown token, 410 with the reason for a used, withdrawn or expired one.
 */
export default defineEventHandler(async (event) => {
  setResponseHeader(event, 'Cache-Control', 'no-store')
  const invitation = await findInvitationByToken(getRouterParam(event, 'token'))
  const refusal = evaluateInvitationUse(invitation as InvitationRecord | null, {})
  if (refusal) {
    throw createError({ statusCode: refusal === 'unknown' ? 404 : 410, statusMessage: INVITATION_USE_MESSAGES[refusal], data: { reason: refusal } })
  }
  const organizations = await useDb().select({ name: hbSchema.organization.name }).from(hbSchema.organization)
    .where(eq(hbSchema.organization.id, invitation!.organizationId)).limit(1)
  const userRole = invitationUserRole(invitation!)
  return {
    email: invitation!.email,
    organizationName: organizations[0]?.name ?? '',
    memberRole: invitation!.role || 'member',
    userRole,
    userRoleLabel: roleLabel(userRole),
    expiresAt: invitation!.expiresAt
  }
})
