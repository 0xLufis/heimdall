import { defineEventHandler, readBody, getRouterParam, createError } from 'h3'
import { automationBackendFetch, requirePresentedAutomationKey, toMappingPatchDto } from '../../../../../utils/securityGroupBackend'

/** Outside-IT automation: partial update of a mapping (`security_groups:write`). */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  requirePresentedAutomationKey(event)
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Mapping ID is required.' })
  return automationBackendFetch(event, `mappings/${encodeURIComponent(id)}`, { method: 'PATCH', body: toMappingPatchDto(await readBody(event)) })
})
