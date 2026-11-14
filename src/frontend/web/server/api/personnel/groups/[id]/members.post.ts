import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { backendFetch } from '../../../../utils/backendFetch'

/** Adds a member (backend: DelegationManagement; an organisation's group only takes that organisation's users). */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Identifier is required.' })
  const body = await readBody(event)
  if (!body?.userId) throw createError({ statusCode: 400, statusMessage: 'userId is required.' })
  return backendFetch(event, `delegation/groups/${encodeURIComponent(id)}/members`, {
    method: 'POST',
    body: { userId: String(body.userId), userName: body.userName ? String(body.userName) : null }
  })
})
