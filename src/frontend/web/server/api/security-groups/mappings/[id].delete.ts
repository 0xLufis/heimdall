import { defineEventHandler, createError, getRouterParam } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ItAdministration')
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Mapping ID is required.' })
  await backendFetch(event, `SecurityGroupMapping/${encodeURIComponent(id)}`, { method: 'DELETE' })
  return { success: true, message: `Mapping '${id}' deleted successfully.` }
})
