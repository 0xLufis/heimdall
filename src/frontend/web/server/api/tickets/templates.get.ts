import { defineEventHandler, getQuery } from 'h3'
import { backendFetch } from '../../utils/backendFetch'

/**
 * The caller's ticket (error) template catalogue from the backend (`GET /api/v1/ticket-templates`:
 * the organisation's own plus shared templates), filtered there by `category`, `machineType` and
 * `search` / `q`: `{ templates, total, categories, errorGroups }`.
 */
export default defineEventHandler(async (event) => {
  const query = getQuery(event)
  const text = (v: unknown) => (typeof v === 'string' && v.trim() ? v.trim() : undefined)
  return backendFetch(event, 'ticket-templates', {
    query: {
      category: text(query.category),
      machineType: text(query.machineType),
      search: text(query.search) ?? text(query.q)
    }
  })
})
