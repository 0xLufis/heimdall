import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { backendFetch } from '../../../../utils/backendFetch'
import { isBackendId, movementCostCenter, toInventoryPart, toPartAuditRecord, type BackendMovementResult } from '../../../../utils/inventoryBackend'

/**
 * Splits one unit off a bulk part into a new serialized part (`POST /api/v1/inventory/{id}/serialize`,
 * `{ serialNumber, machineId?, name?, displayName? }`), booked in the usage ledger. 409 when the stock
 * is empty. The new unit is named in the same backend write: `customIdentifier` (backend `name`);
 * without it, a unit of a bulk part logged from a template gets the template's next identifier, which
 * the backend reserves inside the split's transaction (the bulk item carries the template link, so the
 * client sends no `templateId`), else the bulk part's identifier. `name` becomes its display name.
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

  const identifier = typeof body?.customIdentifier === 'string' && body.customIdentifier.trim() ? body.customIdentifier.trim() : null
  const displayName = typeof body?.name === 'string' && body.name.trim() ? body.name.trim() : null
  const result = await backendFetch<BackendMovementResult>(event, `inventory/${encodeURIComponent(id)}/serialize`, {
    method: 'POST',
    body: {
      quantity: 1,
      serialNumber,
      name: identifier,
      displayName,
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
