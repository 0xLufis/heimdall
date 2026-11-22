import { afterEach, describe, expect, it, vi } from 'vitest'

// The BFF parts store used to be pre-filled with 8 sample tags, the 12 canonical fixture parts and
// their audit log in every build and organisation, and threw at start-up when fixtures/ was absent
// (a release image). Now: the pre-fill only with dev features on, empty otherwise, never fatal.
const fixture = vi.hoisted(() => ({ missing: false }))
vi.mock('~~/server/utils/datasetLoader', async (importOriginal) => {
  const actual = await importOriginal<any>()
  return {
    ...actual,
    getCanonicalInventoryParts: () => {
      if (fixture.missing) throw new Error('Could not locate fixtures/canonical_inventory_dataset.json')
      return actual.getCanonicalInventoryParts()
    },
    getCanonicalInventoryAuditLogs: () => {
      if (fixture.missing) throw new Error('Could not locate fixtures/canonical_inventory_dataset.json')
      return actual.getCanonicalInventoryAuditLogs()
    }
  }
})

import { partsInventoryStore, partsInventoryStoreFor } from '~~/server/utils/partsInventoryStore'

const ORIGINAL_ENV = { ...process.env }

afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  fixture.missing = false
  partsInventoryStore.resetToSeed()
})

describe('BFF parts store pre-fill', () => {
  it('starts empty without dev features: no sample parts, tags or audit entries', () => {
    delete process.env.VITEST
    delete process.env.HEIMDALL_ENABLE_DEV
    const store = partsInventoryStoreFor('org-release-tenant')
    const { parts, kpis } = store.getAllParts()
    expect(parts).toEqual([])
    expect(kpis.totalPartsCount).toBe(0)
    expect(kpis.totalWarehouseValuationEur).toBe(0)
    expect(store.getKnownTags()).toEqual([])
    expect(store.getAuditLog()).toEqual([])
  })

  it('pre-fills the samples with dev features on', () => {
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    partsInventoryStore.resetToSeed()
    expect(partsInventoryStore.getAllParts().parts.length).toBeGreaterThan(0)
    expect(partsInventoryStore.getKnownTags().length).toBe(8)
  })

  it('does not throw when the fixture is missing', () => {
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    fixture.missing = true
    expect(() => partsInventoryStore.resetToSeed()).not.toThrow()
    expect(partsInventoryStore.getAllParts().parts).toEqual([])
    expect(partsInventoryStore.getAuditLog()).toEqual([])
  })
})
