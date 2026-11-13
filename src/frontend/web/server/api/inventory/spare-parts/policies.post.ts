import { defineEventHandler, readBody, createError } from 'h3'
import { partsInventoryStoreFor } from '../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'
import { requirePolicy } from '../../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const body = await readBody(event)
  if (!body || !body.id) {
    throw createError({ statusCode: 400, message: 'Policy ID is required.' })
  }

  try {
    const updated = store.updateSparePartPolicy(body.id, {
      fractionalRatio: body.fractionalRatio !== undefined ? Number(body.fractionalRatio) : undefined,
      upperBoundQuantity: body.upperBoundQuantity !== undefined ? Number(body.upperBoundQuantity) : undefined,
      upperBoundCostEur: body.upperBoundCostEur !== undefined ? Number(body.upperBoundCostEur) : undefined,
      activeMachinesInProduction: body.activeMachinesInProduction !== undefined ? Number(body.activeMachinesInProduction) : undefined
    })

    return {
      success: true,
      sparePart: updated
    }
  } catch (err: any) {
    throw createError({
      statusCode: 400,
      message: err.message || 'Failed to update spare part policy.'
    })
  }
})
