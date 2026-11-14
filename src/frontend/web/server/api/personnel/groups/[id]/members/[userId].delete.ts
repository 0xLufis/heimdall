import { defineEventHandler, getRouterParam, createError } from 'h3'
import { backendFetch } from '../../../../../utils/backendFetch'

/** Removes a member; answers the updated group. */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  const userId = getRouterParam(event, 'userId')
  if (!id || !userId) throw createError({ statusCode: 400, statusMessage: 'Identifier is required.' })
  return backendFetch(event, `delegation/groups/${encodeURIComponent(id)}/members/${encodeURIComponent(userId)}`, { method: 'DELETE' })
})
