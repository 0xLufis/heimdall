import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { backendFetch } from '../../../../utils/backendFetch'
import { isBackendId, LIFECYCLE_TRANSITIONS, toInventoryPart, toPartAuditRecord, type BackendMovementResult } from '../../../../utils/inventoryBackend'

/**
 * Lifecycle transitions (`in_machine`, `removed_from_machine`, `decommissioned`, `donor`, `scrap`)
 * as backend condition / equipment status changes (`POST /api/v1/inventory/{id}/lifecycle`), booked
 * in the usage ledger.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const id = getRouterParam(event, 'id')
  if (!id || !isBackendId(id)) throw createError({ statusCode: 404, statusMessage: `Part "${id}" not found.` })
  const body = await readBody(event).catch(() => null)
  const transition = LIFECYCLE_TRANSITIONS[String(body?.toState || '')]
  if (!transition) {
    throw createError({ statusCode: 400, statusMessage: `toState must be one of ${Object.keys(LIFECYCLE_TRANSITIONS).join(', ')}.` })
  }
  const options = body?.options || {}
  const machineId = isBackendId(String(options.machineId || '')) ? options.machineId : null
  if (body.toState === 'in_machine' && !machineId) {
    throw createError({ statusCode: 400, statusMessage: 'Installing a part needs the station (machineId).' })
  }

  const result = await backendFetch<BackendMovementResult>(event, `inventory/${encodeURIComponent(id)}/lifecycle`, {
    method: 'POST',
    body: {
      condition: transition.condition,
      equipmentStatus: transition.equipmentStatus ?? null,
      machineId,
      notes: [options.justification, options.notes].filter((v: unknown) => typeof v === 'string' && v.trim()).join(' · ') || null
    }
  })
  const part = toInventoryPart(result.item)
  return { success: true, part, record: toPartAuditRecord(result.record, part) }
})
