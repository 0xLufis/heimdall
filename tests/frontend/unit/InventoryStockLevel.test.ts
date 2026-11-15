import { describe, it, expect } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { stockBadgeOf, stockLevelLabel, stockLevelOf } from '~/utils/stockLevel'

// The registry's stock badges follow the same rule as its rollup counters (stockAlertStatus). They used
// to force a minimum of 1, so every serialized item (quantity 1, minimum 0) showed "Low (1)" while the
// Low Stock counter said 0.
describe('inventory stock level badges', () => {
  it('a serialized item is never low or depleted', () => {
    const servo = { trackingType: 'serialized', quantity: 1, minQuantity: 0, stockAlertStatus: 'optimal' }
    expect(stockLevelOf(servo)).toBe('optimal')
    expect(stockBadgeOf(servo).label).toBe('Serialized')
    expect(stockLevelLabel(servo)).toBe('Serialized')
  })

  it('bulk stock follows the server status the counters use', () => {
    expect(stockBadgeOf({ trackingType: 'bulk', quantity: 50, minQuantity: 10, stockAlertStatus: 'optimal' }).label).toBe('In Stock (50)')
    expect(stockBadgeOf({ trackingType: 'bulk', quantity: 5, minQuantity: 10, stockAlertStatus: 'low_stock' }).label).toBe('Low (5)')
    expect(stockBadgeOf({ trackingType: 'bulk', quantity: 0, minQuantity: 3, stockAlertStatus: 'out_of_stock' }).label).toBe('Depleted (0)')
    // One unit with no minimum is in stock, not low.
    expect(stockBadgeOf({ trackingType: 'bulk', quantity: 1, minQuantity: 0, stockAlertStatus: 'optimal' }).label).toBe('In Stock (1)')
    expect(stockLevelLabel({ trackingType: 'bulk', quantity: 5, minQuantity: 10, stockAlertStatus: 'low_stock' })).toBe('Low')
  })

  it('without a server status it applies the same rule, with no invented minimum', () => {
    expect(stockLevelOf({ trackingType: 'bulk', quantity: 1, minQuantity: 0 })).toBe('optimal')
    expect(stockLevelOf({ trackingType: 'bulk', quantity: 2, minQuantity: 2 })).toBe('low_stock')
    expect(stockLevelOf({ trackingType: 'bulk', stockQuantity: 0 })).toBe('out_of_stock')
  })

  it('the table, card grid and inspector all use it', () => {
    const web = resolve(__dirname, '../../../src/frontend/web/app/components')
    for (const file of ['dashboard/InventoryTable.vue', 'inventory/InventoryCardGrid.vue', 'inventory/AssetDetailInspector.vue']) {
      const source = readFileSync(resolve(web, file), 'utf8')
      expect(source).toContain("from '~/utils/stockLevel'")
      expect(source).not.toMatch(/minQuantity \|\| 1/)
    }
  })
})
