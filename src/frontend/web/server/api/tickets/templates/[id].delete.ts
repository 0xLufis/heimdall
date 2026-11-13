import { defineEventHandler, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'
import { isGuid } from '../../../utils/ticketsStore'

/** Deletes a template in the backend as the caller (FunctionalSettingsManagement). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'FunctionalSettingsManagement')
  const id = event.context.params?.id
  if (!isGuid(id)) throw createError({ statusCode: 404, statusMessage: 'Template not found' })
  await backendFetch(event, `ticket-templates/${id}`, { method: 'DELETE' })
  return { success: true }
})
