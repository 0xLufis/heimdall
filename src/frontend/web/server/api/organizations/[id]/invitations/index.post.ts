import { defineEventHandler, getRouterParam, readBody, createError, setResponseStatus } from 'h3'
import { sql } from 'drizzle-orm'
import { useDb } from '../../../../utils/db'
import * as hbSchema from '../../../../database/drizzle/schema'
import { requireUser } from '../../../../utils/authz'
import { requireOrganization } from '../../../../utils/organizationAccess'
import { requireInvitationActor } from '../../../../utils/invitationAccess'
import { createInvitation, publicInvitation } from '../../../../utils/invitationStore'
import { normalizeInvitationEmail } from '../../../../utils/invitationRules'
import { DEFAULT_ROLE, normalizeRole } from '../../../../../shared/roles'

/**
 * Invites an e-mail address into this organization: body
 * `{ email, role?, userRole? }` (member role in the organization, default member; Heimdall role of
 * the account, default `user`). Answers 201 with the invitation and its one-time `token`. The app
 * sends no mail: the inviter hands over the link `/auth/signup?invitation=<token>`. The token is not
 * stored and cannot be read again (POST .../invitations/:id/reissue makes a new one).
 *
 * An address that already has an account is invited too (`accountExists: true`): that person signs
 * in and accepts (POST /api/invitations/:token/accept), so nobody becomes a member of an organisation
 * without consenting (security review r10 E3). Such an invitation never changes the account's role:
 * it is stored with the default role `user` whatever was asked (the role only matters if the account
 * is gone by the time the link is used, and then `user` is the least it can create).
 */
export default defineEventHandler(async (event) => {
  await requireUser(event) // 401 before anything about the organization is told
  const organization = await requireOrganization(getRouterParam(event, 'id'))
  const body = await readBody(event).catch(() => ({}))
  const memberRole = typeof body?.role === 'string' && body.role ? body.role : 'member'
  const userRole = normalizeRole(body?.userRole) || DEFAULT_ROLE
  // The least invitation first: whether the address has an account is told only to those who may invite.
  const caller = await requireInvitationActor(event, organization.id, { memberRole, userRole: DEFAULT_ROLE })

  const email = normalizeInvitationEmail(body?.email)
  if (!/^[^\s@]+@[^\s@]+$/.test(email)) throw createError({ statusCode: 400, statusMessage: 'A valid e-mail address is required.' })
  const existing = await useDb().select({ id: hbSchema.user.id }).from(hbSchema.user).where(sql`lower(${hbSchema.user.email}) = ${email}`).limit(1)
  const accountExists = !!existing[0]
  const invitedRole = accountExists ? DEFAULT_ROLE : userRole
  if (invitedRole !== DEFAULT_ROLE) await requireInvitationActor(event, organization.id, { memberRole, userRole: invitedRole })

  const { invitation, token } = await createInvitation({ organizationId: organization.id, email, memberRole, userRole: invitedRole, inviterId: caller.id })
  setResponseStatus(event, 201)
  return { success: true, accountExists, invitation: publicInvitation(invitation), token }
})
