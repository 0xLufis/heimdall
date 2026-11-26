import { defineEventHandler, getRouterParam, createError, setResponseHeader } from 'h3'
import { randomUUID } from 'node:crypto'
import { and, eq } from 'drizzle-orm'
import { useDb } from '../../../utils/db'
import * as hbSchema from '../../../database/drizzle/schema'
import { requireUser } from '../../../utils/authz'
import { findInvitationByToken } from '../../../utils/invitationStore'
import { INVITATION_USE_MESSAGES, evaluateInvitationUse, type InvitationRecord } from '../../../utils/invitationRules'
import { evictBackendSessionCacheForUser } from '../../../utils/sessionSync'

/**
 * An existing account accepts an invitation into an organisation (security review r10 E3: nobody
 * becomes a member without consenting). The caller must be signed in (this route sits under the
 * public `/api/invitations` prefix, so the handler checks), the invitation must be pending and
 * unexpired, and it must have been issued for the caller's own e-mail address. The invitation is
 * used up by a conditional update (single use), then the member row it names is added with the
 * invitation's member role; the account's own Heimdall role is never changed.
 *
 * 401 signed out, 404 unknown token, 410 used / withdrawn / expired, 403 issued for another address
 * (the same answers the invitation lookup gives the token holder).
 */
export default defineEventHandler(async (event) => {
  setResponseHeader(event, 'Cache-Control', 'no-store')
  const caller = await requireUser(event)
  const invitation = await findInvitationByToken(getRouterParam(event, 'token'))
  const refusal = evaluateInvitationUse(invitation as InvitationRecord | null, { email: caller.email ?? '' })
  if (refusal) {
    const statusCode = refusal === 'unknown' ? 404 : refusal === 'wrong-email' ? 403 : 410
    throw createError({ statusCode, statusMessage: INVITATION_USE_MESSAGES[refusal], data: { reason: refusal } })
  }

  const db = useDb()
  const accepted = await db.update(hbSchema.invitation).set({ status: 'accepted' })
    .where(and(eq(hbSchema.invitation.id, invitation!.id), eq(hbSchema.invitation.status, 'pending')))
    .returning({ organizationId: hbSchema.invitation.organizationId, role: hbSchema.invitation.role })
  const used = accepted[0]
  if (!used) throw createError({ statusCode: 410, statusMessage: INVITATION_USE_MESSAGES.used, data: { reason: 'used' } })

  const existing = await db.select({ id: hbSchema.member.id }).from(hbSchema.member)
    .where(and(eq(hbSchema.member.userId, caller.id), eq(hbSchema.member.organizationId, used.organizationId))).limit(1)
  if (!existing[0]) {
    await db.insert(hbSchema.member).values({ id: randomUUID(), organizationId: used.organizationId, userId: caller.id, role: used.role || 'member', createdAt: new Date() })
  }
  await evictBackendSessionCacheForUser(caller.id)
  return { success: true, organizationId: used.organizationId, alreadyMember: !!existing[0] }
})
