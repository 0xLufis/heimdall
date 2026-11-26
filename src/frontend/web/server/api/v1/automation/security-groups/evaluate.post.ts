import { defineEventHandler, readBody, createError } from 'h3'
import { automationBackendFetch, requirePresentedAutomationKey } from '../../../../utils/securityGroupBackend'

/**
 * Outside-IT automation pre-flight (`security_groups:evaluate`): which roles and organisations the
 * directory groups resolve to, over the mappings visible to the key.
 */
export default defineEventHandler(async (event) => {
  requirePresentedAutomationKey(event)
  const body = await readBody(event)
  const groupIdentifiers: string[] = Array.isArray(body?.groupIdentifiers)
    ? body.groupIdentifiers.filter((g: unknown) => typeof g === 'string')
    : typeof body?.groupIdentifiers === 'string'
      ? body.groupIdentifiers.split('\n').map((s: string) => s.trim()).filter(Boolean)
      : []
  if (groupIdentifiers.length === 0) {
    throw createError({ statusCode: 400, statusMessage: 'Bad Request: "groupIdentifiers" must be a non-empty array of group IDs or DNs.' })
  }
  return automationBackendFetch(event, 'evaluate', { method: 'POST', body: { groupIdentifiers } })
})
