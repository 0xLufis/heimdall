import type { InventoryAuditLog, PartAuditRecord } from '~/types/inventory'
import { currentAppLocale, enumText, translate } from '~/composables/useAppI18n'

/**
 * A usage-ledger row (backend `InventoryUsageRecord`, mapped by the BFF to `PartAuditRecord`) as the
 * inspector's audit line: the quantity before is the quantity after minus the signed change.
 */
export function ledgerRowToAuditLog(r: PartAuditRecord): InventoryAuditLog {
  const after = typeof r.newState?.quantity === 'number' ? r.newState.quantity as number : undefined
  const delta = typeof r.quantityDelta === 'number' ? r.quantityDelta : undefined
  const cc = r.costCenter
  const costCenter = cc ? [cc.prodLine, cc.project, cc.department].filter(Boolean).join(' / ') : ''
  const condition = typeof r.newState?.condition === 'string'
    ? translate(currentAppLocale(), 'inventory.audit.conditionNote', { condition: enumText('inventory.condition', r.newState.condition) })
    : ''
  return {
    id: r.id,
    action: r.action,
    timestamp: r.timestamp,
    details: [r.notes, condition].filter(Boolean).join(' · ') || undefined,
    previousQuantity: after !== undefined && delta !== undefined ? after - delta : undefined,
    newQuantity: after,
    performedBy: r.actorName,
    costCenter: costCenter || undefined
  }
}
