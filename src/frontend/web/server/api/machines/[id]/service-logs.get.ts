import { defineEventHandler, createError, getQuery, getRouterParam } from 'h3'
import { backendFetch } from '../../../utils/backendFetch'

/**
 * A machine's service journal (backend `GET /api/v1/Machine/{id}/service-logs`, newest first; id or
 * custom identifier). `limit` (1-500, default 100) and `before` (ISO timestamp) page it.
 */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Machine identifier is required.' })
  const q = getQuery(event)
  const limit = Math.min(500, Math.max(1, Number(q.limit) || 100))
  const before = typeof q.before === 'string' && !Number.isNaN(Date.parse(q.before)) ? q.before : undefined
  return backendFetch<unknown[]>(event, `Machine/${encodeURIComponent(id)}/service-logs`, { query: { limit, ...(before ? { before } : {}) } })
})
