import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { backendFetch } from '../../../../utils/backendFetch'
import { isBackendId, movementCostCenter, toInventoryPart, toPartAuditRecord, type BackendMovementResult } from '../../../../utils/inventoryBackend'

/**
 * Splits one unit off a bulk part into a new serialized part (`POST /api/v1/inventory/{id}/serialize`,
 * `{ serialNumber, machineId? }`), booked in the usage ledger. 409 when the stock is empty.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const id = getRouterParam(event, 'id')
  if (!id || !isBackendId(id)) throw createError({ statusCode: 404, statusMessage: `Part "${id}" not found.` })
  const body = await readBody(event).catch(() => null)
  const serialNumber = typeof body?.serialNumber === 'string' ? body.serialNumber.trim() : ''
  if (!serialNumber) throw createError({ statusCode: 400, statusMessage: 'A serial number is required to serialize a unit.' })
  const machineId = isBackendId(String(body?.machineId || '')) ? body.machineId : null
  if (!machineId && !(typeof body?.justification === 'string' && body.justification.trim())) {
    throw createError({ statusCode: 400, statusMessage: 'Link the unit to a station or give a justification.' })
  }

  const result = await backendFetch<BackendMovementResult>(event, `inventory/${encodeURIComponent(id)}/serialize`, {
    method: 'POST',
    body: {
      quantity: 1,
      serialNumber,
      machineId,
      costCenter: body?.costCenter ? movementCostCenter(body.costCenter) : null,
      notes: [body?.justification, body?.wbsElement ? `WBS ${body.wbsElement}` : null].filter(Boolean).join(' · ') || null
    }
  })
  const part = toInventoryPart(result.item)
  return {
    success: true,
    part,
    serializedPart: result.serializedItem ? toInventoryPart(result.serializedItem) : null,
    record: toPartAuditRecord(result.record, part)
  }
})
