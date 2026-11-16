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
 * Invites an e-mail address to create an account in this organization: body
 * `{ email, role?, userRole? }` (member role in the organization, default member; Heimdall role of
 * the account, default `user`). Answers 201 with the invitation and its one-time `token`. The app
 * sends no mail: the inviter hands over the link `/auth/signup?invitation=<token>`. The token is not
 * stored and cannot be read again (POST .../invitations/:id/reissue makes a new one).
 * 409 when the address already has an account (add it as a member instead).
 */
export default defineEventHandler(async (event) => {
  await requireUser(event) // 401 before anything about the organization is told
  const organization = await requireOrganization(getRouterParam(event, 'id'))
  const body = await readBody(event).catch(() => ({}))
  const memberRole = typeof body?.role === 'string' && body.role ? body.role : 'member'
  const userRole = normalizeRole(body?.userRole) || DEFAULT_ROLE
  const caller = await requireInvitationActor(event, organization.id, { memberRole, userRole })

  const email = normalizeInvitationEmail(body?.email)
  if (!/^[^\s@]+@[^\s@]+$/.test(email)) throw createError({ statusCode: 400, statusMessage: 'A valid e-mail address is required.' })
  const existing = await useDb().select({ id: hbSchema.user.id }).from(hbSchema.user).where(sql`lower(${hbSchema.user.email}) = ${email}`).limit(1)
  if (existing[0]) throw createError({ statusCode: 409, statusMessage: `${email} already has an account. Add it as a member instead.` })

  const { invitation, token } = await createInvitation({ organizationId: organization.id, email, memberRole, userRole, inviterId: caller.id })
  setResponseStatus(event, 201)
  return { success: true, invitation: publicInvitation(invitation), token }
})
