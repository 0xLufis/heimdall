import { defineEventHandler, getRouterParam, getQuery, createError } from 'h3'
import { backendFetch } from '../../../utils/backendFetch'

/**
 * "Who covers station X": the backend's own resolution (`GET delegation/resolve/{id}`, the same one
 * tickets are routed with) for the asked discipline, plus the machine's direct, inherited and
 * technology dedications (`GET delegation/machine/{id}/dedications`).
 */
export default defineEventHandler(async (event) => {
  const machineId = getRouterParam(event, 'machineId')
  if (!machineId) throw createError({ statusCode: 400, statusMessage: 'Machine id is required.' })
  const query = getQuery(event)
  const discipline = Number(query.discipline) || 99
  const scheduleType = Number(query.scheduleType) || 1
  const id = encodeURIComponent(machineId)
  const [resolved, dedications] = await Promise.all([
    backendFetch(event, `delegation/resolve/${id}`, { query: { discipline, scheduleType } }),
    backendFetch(event, `delegation/machine/${id}/dedications`).catch(() => null)
  ])
  return { resolved, dedications }
})
