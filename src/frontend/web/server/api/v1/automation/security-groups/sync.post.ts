import { defineEventHandler, readBody, createError } from 'h3'
import { automationBackendFetch, requirePresentedAutomationKey } from '../../../../utils/securityGroupBackend'

/** Most group identifiers per sync (backend `AutomationSecurityGroupController.MaxSyncGroups`). */
const MAX_SYNC_GROUPS = 500

/**
 * Outside-IT membership sync (`security_groups:write`): enrolls the user (`userId` or `email`) as a
 * member of every organisation an enabled mapping visible to the key assigns to one of
 * `groupIdentifiers`; additive, audited with the optional `ticketId`. Forwarded with only the
 * presented key (`X-Api-Key`); the backend authenticates it and applies its scopes and organisation.
 */
export default defineEventHandler(async (event) => {
  requirePresentedAutomationKey(event)
  const body = await readBody(event).catch(() => null)
  const text = (v: unknown) => (typeof v === 'string' && v.trim() ? v.trim() : undefined)
  const userId = text(body?.userId)
  const email = text(body?.email)
  const groupIdentifiers: string[] = Array.isArray(body?.groupIdentifiers)
    ? body.groupIdentifiers.filter((g: unknown): g is string => typeof g === 'string' && g.trim().length > 0).map((g: string) => g.trim())
    : []
  if ((!userId && !email) || groupIdentifiers.length === 0) {
    throw createError({ statusCode: 400, statusMessage: 'Bad Request: "userId" (or "email") and a non-empty "groupIdentifiers" array are required.' })
  }
  if (groupIdentifiers.length > MAX_SYNC_GROUPS) {
    throw createError({ statusCode: 400, statusMessage: `At most ${MAX_SYNC_GROUPS} group identifiers per sync.` })
  }
  return automationBackendFetch(event, 'sync', {
    method: 'POST',
    body: { ...(userId ? { userId } : { email }), groupIdentifiers, ...(text(body?.ticketId) ? { ticketId: text(body?.ticketId) } : {}) }
  })
})
