import { describe, it, expect } from 'vitest'
import { changeTouchesWindow, registryRequestSize, REGISTRY_MAX_PAGE_SIZE, REGISTRY_PAGE_SIZE } from '~/composables/useInventoryRegistry'
import { recordInventoryEvent, takePendingChange } from '~/composables/useInventoryLive'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

// The registry page pages through GET /api/inventory/registry: the virtual table is count-driven
// (total rows), asks for the pages its window needs, and a hub change refetches the loaded window only
// when it concerns it.
describe('registry client paging', () => {
  it('asks for whole pages, at most one maximal page per request', () => {
    expect(registryRequestSize(0, 30)).toBe(REGISTRY_PAGE_SIZE)
    expect(registryRequestSize(100, 160)).toBe(REGISTRY_PAGE_SIZE)
    expect(registryRequestSize(100, 320)).toBe(300)
    expect(registryRequestSize(0, 5000)).toBe(REGISTRY_MAX_PAGE_SIZE)
    expect(registryRequestSize(200, 100)).toBe(REGISTRY_PAGE_SIZE)
  })

  it('refetches the window for changes of loaded rows, row-set changes and unnamed changes only', () => {
    const loaded = new Set(['a', 'b'])
    expect(changeTouchesWindow({ itemIds: ['b'], sources: ['InventoryChanged'] }, loaded)).toBe(true)
    expect(changeTouchesWindow({ itemIds: ['z'], sources: ['InventoryChanged'] }, loaded)).toBe(false)
    expect(changeTouchesWindow({ itemIds: ['z'], sources: ['InventoryCreated'] }, loaded)).toBe(true)
    expect(changeTouchesWindow({ itemIds: ['z'], sources: ['InventoryDeleted'] }, loaded)).toBe(true)
    expect(changeTouchesWindow({ itemIds: null, sources: ['MQTT_Telemetry'] }, loaded)).toBe(true)
  })

  it('the hub events of one coalescing window collapse into one change', () => {
    takePendingChange()
    recordInventoryEvent({ source: 'InventoryChanged', itemIds: ['a'] })
    recordInventoryEvent({ source: 'InventoryChanged', itemIds: ['b', 'a'] })
    expect(takePendingChange()).toEqual({ itemIds: ['a', 'b'], sources: ['InventoryChanged'] })
    // An event without ids (agent report) makes the whole change unnamed.
    recordInventoryEvent({ source: 'InventoryChanged', itemIds: ['a'] })
    recordInventoryEvent({ source: 'MQTT_Telemetry', itemIds: null })
    expect(takePendingChange()).toEqual({ itemIds: null, sources: ['InventoryChanged', 'MQTT_Telemetry'] })
    expect(takePendingChange()).toEqual({ itemIds: [], sources: [] })
  })

  it('the table is count-driven and the page feeds it the server total and pages', () => {
    const web = resolve(__dirname, '../../../src/frontend/web')
    const table = readFileSync(resolve(web, 'app/components/dashboard/InventoryTable.vue'), 'utf8')
    expect(table).toMatch(/const rowCount = computed\(\(\) => Math\.max\(props\.items\.length, props\.totalCount \?\? 0\)\)/)
    expect(table).toMatch(/emit\('need-rows', end\)/)
    const page = readFileSync(resolve(web, 'app/pages/dashboard/inventory/index.vue'), 'utf8')
    expect(page).toMatch(/:total-count="registry\.total\.value"/)
    expect(page).toMatch(/@need-rows="registry\.ensureLoaded"/)
    expect(page).not.toMatch(/const filteredItems = computed/)
  })
})
