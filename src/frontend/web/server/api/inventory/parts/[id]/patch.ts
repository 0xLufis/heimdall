import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { backendFetch } from '../../../../utils/backendFetch'
import { isBackendId, toInventoryPart, type BackendMovementResult } from '../../../../utils/inventoryBackend'

const CONDITIONS: Record<string, string> = { new: 'New', used: 'Used', donor: 'Donor', obsolete: 'Obsolete', scrap: 'Scrap' }

/**
 * Condition changes go through the backend lifecycle endpoint (booked in the usage ledger). The
 * backend stores no operational state, wear or resell price: those answer 501.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const id = getRouterParam(event, 'id')
  if (!id || !isBackendId(id)) throw createError({ statusCode: 404, statusMessage: `Part "${id}" not found.` })
  const body = await readBody(event).catch(() => null)
  const condition = CONDITIONS[String(body?.condition || '').toLowerCase()]
  if (!condition) {
    throw createError({ statusCode: 501, statusMessage: 'Operational state and resell price updates are not available: the inventory backend does not store them.' })
  }
  const result = await backendFetch<BackendMovementResult>(event, `inventory/${encodeURIComponent(id)}/lifecycle`, {
    method: 'POST',
    body: { condition }
  })
  return { success: true, part: toInventoryPart(result.item) }
})
