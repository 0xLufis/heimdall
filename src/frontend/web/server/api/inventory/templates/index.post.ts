import { defineEventHandler, readBody, createError } from 'h3'
import { partsInventoryStoreFor } from '../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'
import { requirePolicy } from '../../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const body = await readBody(event)

  if (!body || !body.template || !body.template.name) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Invalid template payload. Template name is required.'
    })
  }

  try {
    const actor = body.actor || { id: 'usr-admin', name: 'Inventory Manager' }
    const created = store.createTemplate(body.template, actor)
    return {
      success: true,
      template: created
    }
  } catch (err: any) {
    throw createError({
      statusCode: 400,
      statusMessage: err.message || 'Failed to create asset template.'
    })
  }
})
