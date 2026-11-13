import { defineEventHandler, getQuery } from 'h3'
import { backendFetch } from '../../../utils/backendFetch'
import { loadBackendParts, toInventoryPart, toPartAuditRecord, type BackendUsageRecord } from '../../../utils/inventoryBackend'

/** The usage ledger of every visible item (`GET /api/v1/inventory/usage?from=&to=&limit=`, newest first). */
export default defineEventHandler(async (event) => {
  const q = getQuery(event)
  const query: Record<string, unknown> = { limit: Math.min(1000, Math.max(1, Number(q.limit) || 200)) }
  for (const key of ['from', 'to'] as const) {
    if (typeof q[key] === 'string' && !Number.isNaN(Date.parse(q[key] as string))) query[key] = q[key]
  }
  const [records, parts] = await Promise.all([
    backendFetch<BackendUsageRecord[]>(event, 'inventory/usage', { query }),
    loadBackendParts(event).catch(() => [])
  ])
  const byId = new Map(parts.map(p => [p.id, toInventoryPart(p)]))
  return { success: true, auditLog: (records || []).map(r => toPartAuditRecord(r, byId.get(r.inventoryItemId))), available: true }
})
