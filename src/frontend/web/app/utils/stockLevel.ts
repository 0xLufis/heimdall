/**
 * The stock level badges of the inventory views (table, card grid, inspector), from the same rule as the
 * registry's rollup counters: the part's `stockAlertStatus` (backend / BFF), which only bulk stock can be
 * low or depleted on. A serialized item is one tracked unit (quantity 1, no minimum), not a stock level:
 * the views used to compare it against a minimum forced to 1 and showed every serialized item "Low (1)"
 * while the Low Stock counter said 0.
 */
export type StockLevel = 'optimal' | 'low_stock' | 'out_of_stock'

export interface StockLevelSource {
  trackingType?: string
  stockAlertStatus?: string
  quantity?: number
  stockQuantity?: number
  minQuantity?: number
  effectiveMinQuantity?: number
}

const LEVELS: readonly string[] = ['optimal', 'low_stock', 'out_of_stock']

export function isSerializedItem(part: StockLevelSource): boolean {
  return part.trackingType === 'serialized'
}

export function stockQuantityOf(part: StockLevelSource): number {
  return Number(part.quantity ?? part.stockQuantity ?? (isSerializedItem(part) ? 1 : 0))
}

export function stockLevelOf(part: StockLevelSource): StockLevel {
  if (isSerializedItem(part)) return 'optimal'
  if (part.stockAlertStatus && LEVELS.includes(part.stockAlertStatus)) return part.stockAlertStatus as StockLevel
  // Rows without the server's status (older payloads): the BFF's rule, without inventing a minimum.
  const quantity = stockQuantityOf(part)
  const min = Number(part.effectiveMinQuantity ?? part.minQuantity ?? 0)
  if (quantity <= 0) return 'out_of_stock'
  return quantity <= min ? 'low_stock' : 'optimal'
}

export const STOCK_LEVEL_CLASS: Record<StockLevel | 'serialized', string> = {
  out_of_stock: 'border-rose-500/40 text-rose-500 bg-rose-500/10',
  low_stock: 'border-amber-500/40 text-amber-500 bg-amber-500/10',
  optimal: 'border-emerald-500/40 text-emerald-500 bg-emerald-500/10',
  serialized: 'border-border text-muted-foreground bg-muted/30'
}

/** Label and colour of the stock badge. */
export function stockBadgeOf(part: StockLevelSource): { label: string; class: string } {
  if (isSerializedItem(part)) return { label: 'Serialized', class: STOCK_LEVEL_CLASS.serialized }
  const quantity = stockQuantityOf(part)
  const level = stockLevelOf(part)
  const label = level === 'out_of_stock' ? `Depleted (${quantity})` : level === 'low_stock' ? `Low (${quantity})` : `In Stock (${quantity})`
  return { label, class: STOCK_LEVEL_CLASS[level] }
}

/** Short status word (inspector). */
export function stockLevelLabel(part: StockLevelSource): string {
  if (isSerializedItem(part)) return 'Serialized'
  const level = stockLevelOf(part)
  return level === 'out_of_stock' ? 'Depleted' : level === 'low_stock' ? 'Low' : 'Optimal'
}
