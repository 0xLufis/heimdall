import { defineEventHandler, readBody, createError } from 'h3'
import { partsInventoryStoreFor } from '../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../utils/organizationPartitions'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const body = await readBody(event)
  if (!body) {
    throw createError({ statusCode: 400, message: 'Request payload is required.' })
  }

  if (!body.machineId || !body.machineName) {
    throw createError({
      statusCode: 400,
      message: 'machineId and machineName are required to import machine assets.'
    })
  }

  if (!body.rawContent && (!body.parsedItems || body.parsedItems.length === 0)) {
    throw createError({
      statusCode: 400,
      message: 'Either rawContent (ChatGPT JSON or BOM text) or parsedItems array is required.'
    })
  }

  const actor = body.actor || { id: 'usr-current', name: 'Inventory Manager' }

  try {
    const result = store.importMachineDocument({
      machineId: body.machineId,
      machineName: body.machineName,
      source: body.source || 'chatgpt',
      rawContent: body.rawContent || '',
      parsedItems: body.parsedItems
    }, actor)

    return result
  } catch (err: any) {
    throw createError({
      statusCode: 400,
      message: err.message || 'Failed to process machine document import.'
    })
  }
})
