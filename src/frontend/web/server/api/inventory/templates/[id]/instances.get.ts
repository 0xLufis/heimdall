import { defineEventHandler, getRouterParam, createError } from 'h3'
import { partsInventoryStoreFor } from '../../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../../utils/organizationPartitions'

export default defineEventHandler(async (event) => {
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const id = getRouterParam(event, 'id')
  if (!id) {
    throw createError({ statusCode: 400, message: 'Template ID parameter is required.' })
  }

  const result = store.getTemplateInstanceTree(id)
  if (!result) {
    throw createError({ statusCode: 404, message: `Asset template "${id}" not found.` })
  }

  return {
    success: true,
    ...result
  }
})
