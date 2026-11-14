import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { backendFetch } from '../../../utils/backendFetch'

/** Edits name, description, discipline and shift pattern (backend: DelegationManagement + tenant write scope). */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Identifier is required.' })
  const body = await readBody(event)
  if (!body?.name || !String(body.name).trim()) throw createError({ statusCode: 400, statusMessage: 'Group name is required.' })
  return backendFetch(event, `delegation/groups/${encodeURIComponent(id)}`, {
    method: 'PUT',
    body: {
      name: String(body.name).trim(),
      description: body.description ?? null,
      discipline: Number(body.discipline) || 99,
      shiftPattern: body.shiftPattern ?? null
    }
  })
})
