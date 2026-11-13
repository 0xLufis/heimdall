import { defineEventHandler, readBody, createError } from 'h3'
import { partsInventoryStore } from '../../utils/partsInventoryStore'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const body = await readBody(event)
  if (!body || !body.name) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Supplier name is required.'
    })
  }

  return partsInventoryStore.createSupplier(body)
})
