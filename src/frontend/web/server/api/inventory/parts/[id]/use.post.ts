import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { backendFetch } from '../../../../utils/backendFetch'
import { isBackendId, movementCostCenter, requireCostCenter, toInventoryPart, toPartAuditRecord, type BackendMovementResult } from '../../../../utils/inventoryBackend'

/**
 * Uses a part: `POST /api/v1/inventory/{id}/use`. Bulk stock is decremented atomically (409 when
 * there is not enough); a serialized part becomes Used (installed in `machineId` when given). The
 * movement and its cost centre are booked in the backend's usage ledger.
 */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Part ID parameter is required.' })
  if (!isBackendId(id)) throw createError({ statusCode: 404, statusMessage: `Part "${id}" not found.` })
  const body = await readBody(event)
  if (!body) throw createError({ statusCode: 400, statusMessage: 'Request body is required.' })

  const costCenter = requireCostCenter(body.costCenter || {
    prodLine: body.prodLine,
    project: body.project,
    department: body.department,
    technician: body.technician,
    notes: body.notes
  })
  const quantity = Math.round(Number(body.quantity ?? 1))
  if (!Number.isFinite(quantity) || quantity <= 0) throw createError({ statusCode: 400, statusMessage: 'Quantity must be a positive whole number.' })

  const result = await backendFetch<BackendMovementResult>(event, `inventory/${encodeURIComponent(id)}/use`, {
    method: 'POST',
    body: {
      quantity,
      costCenter: movementCostCenter(costCenter),
      machineId: isBackendId(String(body.machineId || '')) ? body.machineId : null,
      ticketId: isBackendId(String(body.ticketId || '')) ? body.ticketId : null
    }
  })
  const part = toInventoryPart(result.item)
  return { success: true, part, costCenter, record: toPartAuditRecord(result.record, part) }
})
