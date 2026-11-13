import { defineEventHandler, getRouterParam, createError } from 'h3'
import { automationBackendFetch } from '../../../../../utils/securityGroupBackend'

/** Outside-IT automation: deprovisions a mapping (`security_groups:write`). */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Mapping ID is required.' })
  await automationBackendFetch(event, `mappings/${encodeURIComponent(id)}`, { method: 'DELETE' })
  return { success: true, message: `Mapping '${id}' deleted.` }
})
