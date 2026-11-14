import { defineEventHandler, getRouterParam, createError } from 'h3'
import { backendFetch } from '../../../utils/backendFetch'

/** One personnel group with members and dedications (`GET /api/v1/delegation/groups/{id}`, tenant-filtered). */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Identifier is required.' })
  return backendFetch(event, `delegation/groups/${encodeURIComponent(id)}`)
})
