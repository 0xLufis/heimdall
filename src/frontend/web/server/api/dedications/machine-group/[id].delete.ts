import { defineEventHandler, getRouterParam, getQuery, createError, setResponseStatus } from 'h3'
import { backendFetch } from '../../../utils/backendFetch'

/** Removes a direct dedication of `targetType` / `targetId` from the machine group. */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  const query = getQuery(event)
  const targetId = typeof query.targetId === 'string' ? query.targetId : ''
  if (!id || !targetId) throw createError({ statusCode: 400, statusMessage: 'Machine group and targetId are required.' })
  await backendFetch(event, `delegation/dedications/machine-group/${encodeURIComponent(id)}`, {
    method: 'DELETE',
    query: { targetType: query.targetType === 'person' ? 'person' : 'group', targetId }
  })
  setResponseStatus(event, 204)
  return null
})
