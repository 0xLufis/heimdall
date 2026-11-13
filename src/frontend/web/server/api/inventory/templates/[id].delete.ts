import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { partsInventoryStoreFor } from '../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'
import { requirePolicy } from '../../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const id = getRouterParam(event, 'id')
  if (!id) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Template ID is required.'
    })
  }

  let actor = { id: 'usr-admin', name: 'Inventory Manager' }
  try {
    const body = await readBody(event)
    if (body?.actor) actor = body.actor
  } catch {
    // Body optional on DELETE
  }

  try {
    const success = store.deleteTemplate(id, actor)
    return {
      success,
      deletedId: id
    }
  } catch (err: any) {
    throw createError({
      statusCode: 400,
      statusMessage: err.message || `Failed to delete asset template "${id}".`
    })
  }
})
