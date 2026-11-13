import { defineEventHandler, createError, getRouterParam } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'

/** Revokes the key in the backend (it stays listed with `revokedAt`); 404 outside the caller's organisation. */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ItAdministration')
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'API Key ID is required.' })
  await backendFetch(event, `automation-api-keys/${encodeURIComponent(id)}`, { method: 'DELETE' })
  return { success: true, message: `API Key '${id}' revoked successfully.` }
})
