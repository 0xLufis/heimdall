import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { backendFetch } from '../../../../utils/backendFetch'
import { isBackendId, movementCostCenter, toBackendUpdatePayload, toInventoryPart, toPartAuditRecord, type BackendInventoryItem, type BackendMovementResult } from '../../../../utils/inventoryBackend'
import { intakeIdentifier } from '../../../../utils/inventoryIntake'

/**
 * Splits one unit off a bulk part into a new serialized part (`POST /api/v1/inventory/{id}/serialize`,
 * `{ serialNumber, machineId? }`), booked in the usage ledger. 409 when the stock is empty.
 * The new unit is named `customIdentifier`, or with `templateId` the template's next instance
 * identifier, reserved atomically in the backend (`POST .../asset-templates/{id}/next-identifier`)
 * once the split succeeded.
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
  let serializedItem: BackendInventoryItem | null = result.serializedItem ?? null
  const identifier = serializedItem ? await intakeIdentifier(event, { customIdentifier: body?.customIdentifier, templateId: body?.templateId }) : undefined
  if (serializedItem && identifier) {
    serializedItem = await backendFetch<BackendInventoryItem>(event, `inventory/${encodeURIComponent(serializedItem.id)}`, {
      method: 'PUT',
      body: toBackendUpdatePayload({ customIdentifier: identifier }, false)
    })
  }
  return {
    success: true,
    part,
    serializedPart: serializedItem ? toInventoryPart(serializedItem) : null,
    record: toPartAuditRecord(result.record, part)
  }
})
