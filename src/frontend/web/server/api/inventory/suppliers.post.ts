import { defineEventHandler, readBody, createError } from 'h3'
import { partsInventoryStoreFor } from '../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../utils/organizationPartitions'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const body = await readBody(event)
  if (!body || !body.name) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Supplier name is required.'
    })
  }

  return store.createSupplier(body)
})
