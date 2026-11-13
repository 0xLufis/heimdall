import { defineEventHandler, readBody, createError, getRouterParam } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'
import { toMappingWriteDto } from '../../../utils/securityGroupBackend'

/** Replaces a mapping's fields in the backend (the UI sends the whole mapping, e.g. to toggle `isEnabled`). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ItAdministration')
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Mapping ID is required.' })
  return backendFetch(event, `SecurityGroupMapping/${encodeURIComponent(id)}`, {
    method: 'PUT',
    body: toMappingWriteDto(await readBody(event))
  })
})
