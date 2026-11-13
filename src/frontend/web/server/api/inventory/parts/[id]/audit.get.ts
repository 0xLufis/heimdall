import { defineEventHandler, getRouterParam, getQuery } from 'h3'
import { backendFetch } from '../../../../utils/backendFetch'
import { isBackendId, toInventoryPart, toPartAuditRecord, loadBackendPart, type BackendUsageRecord } from '../../../../utils/inventoryBackend'

/** The part's usage ledger (`GET /api/v1/inventory/{id}/usage`, newest first). */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id') || ''
  if (!isBackendId(id)) return { success: true, auditLog: [], available: true }
  const limit = Math.min(500, Math.max(1, Number(getQuery(event).limit) || 100))
  const [part, records] = await Promise.all([
    loadBackendPart(event, id),
    backendFetch<BackendUsageRecord[]>(event, `inventory/${encodeURIComponent(id)}/usage`, { query: { limit } })
  ])
  const mapped = toInventoryPart(part)
  return { success: true, auditLog: (records || []).map(r => toPartAuditRecord(r, mapped)), available: true }
})
