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

  const body = await readBody(event)
  if (!body || !body.updates) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Update payload is required.'
    })
  }

  try {
    const actor = body.actor || { id: 'usr-admin', name: 'Inventory Manager' }
    const updated = store.updateTemplate(id, body.updates, actor)
    return {
      success: true,
      template: updated
    }
  } catch (err: any) {
    throw createError({
      statusCode: 400,
      statusMessage: err.message || `Failed to update asset template "${id}".`
    })
  }
})
