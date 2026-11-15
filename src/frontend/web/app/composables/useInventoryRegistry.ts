import { computed, ref, shallowRef, toValue, watch, type MaybeRefOrGetter } from 'vue'
import type { InventoryPart } from '~/types/inventory'
import type { InventoryChange } from '~/composables/useInventoryLive'
import { fetchErrorMessage } from '~/utils/fetchError'

/** Rows per request while scrolling (the backend's default page). */
export const REGISTRY_PAGE_SIZE = 100
/** Largest single request (the backend's limit): a jump down the list is filled in pages of this size. */
export const REGISTRY_MAX_PAGE_SIZE = 500
/** Sources of hub events that add or remove rows: the window is refetched even when no loaded row changed. */
const ROW_SET_SOURCES = new Set(['InventoryCreated', 'InventoryDeleted', 'InventoryImported'])

export interface RegistryFilters {
  q?: string
  category?: 'hardware' | 'software'
  trackingType?: 'serialized' | 'bulk'
  stockAlert?: 'optimal' | 'low_stock' | 'out_of_stock'
  /** Unset: every placement. */
  placement?: 'in_stock' | 'in_machine'
  sort?: 'identifier' | 'name' | 'manufacturer' | 'location' | 'stock' | 'price'
  dir?: 'asc' | 'desc'
}

export interface RegistryRollups {
  all: number
  optimal: number
  lowStock: number
  outOfStock: number
  serialized: number
  bulk: number
}

interface RegistryPageResponse {
  items: InventoryPart[]
  nextCursor: string | null
  total: number
  rollups: RegistryRollups
  kpis: Record<string, number>
  pagedBy: 'backend' | 'bff'
}

const EMPTY_ROLLUPS: RegistryRollups = { all: 0, optimal: 0, lowStock: 0, outOfStock: 0, serialized: 0, bulk: 0 }

/** How many rows to ask for so that `loaded` reaches `needed`: whole pages, at most one maximal page. */
export function registryRequestSize(loaded: number, needed: number): number {
  const missing = Math.max(0, needed - loaded)
  const pages = Math.max(1, Math.ceil(missing / REGISTRY_PAGE_SIZE))
  return Math.min(REGISTRY_MAX_PAGE_SIZE, pages * REGISTRY_PAGE_SIZE)
}

/** True when a coalesced inventory change may alter the loaded rows (or which rows the filter has). */
export function changeTouchesWindow(change: InventoryChange, loadedIds: ReadonlySet<string>): boolean {
  if (!change.itemIds) return true
  if (change.sources.some(s => ROW_SET_SOURCES.has(s))) return true
  return change.itemIds.some(id => loadedIds.has(id))
}

/**
 * The parts registry, a page at a time (`GET /api/inventory/registry`). `rows` holds the pages loaded
 * so far in order; `total` is the size of the whole filtered list, so a count-driven virtual table
 * (useVirtualRows) gets its full scroll height and calls `ensureLoaded(range.end)` for the window.
 * Filter changes start again from the first page; `applyChange` (from useInventoryLive) refetches the
 * window only when the change concerns it, otherwise just the counts.
 */
export function useInventoryRegistry(filters: MaybeRefOrGetter<RegistryFilters>, currency: MaybeRefOrGetter<string>) {
  const rows = shallowRef<InventoryPart[]>([])
  const total = ref(0)
  const rollups = ref<RegistryRollups>({ ...EMPTY_ROLLUPS })
  const kpis = ref<Record<string, number> | null>(null)
  const nextCursor = ref<string | null>(null)
  const loading = ref(false)
  const error = ref<string | null>(null)
  const pagedBy = ref<'backend' | 'bff' | null>(null)

  // Responses of a superseded request (filters changed meanwhile) are dropped.
  let generation = 0
  let inflight: Promise<void> | null = null

  const request = (limit: number, cursor?: string | null) => {
    const f = toValue(filters)
    return $fetch<RegistryPageResponse>('/api/inventory/registry', {
      params: {
        limit,
        cursor: cursor || undefined,
        q: f.q?.trim() || undefined,
        category: f.category,
        trackingType: f.trackingType,
        stockAlert: f.stockAlert,
        placement: f.placement,
        sort: f.sort,
        dir: f.dir,
        currency: toValue(currency)
      }
    })
  }

  const accept = (page: RegistryPageResponse) => {
    total.value = page.total
    rollups.value = page.rollups ?? { ...EMPTY_ROLLUPS }
    kpis.value = page.kpis ?? null
    pagedBy.value = page.pagedBy ?? null
  }

  /** Loads the first `size` rows again (filters changed, or the window must be refreshed). */
  const reload = async (size = REGISTRY_PAGE_SIZE) => {
    const mine = ++generation
    loading.value = rows.value.length === 0
    error.value = null
    const run = (async () => {
      try {
        const page = await request(Math.min(REGISTRY_MAX_PAGE_SIZE, Math.max(REGISTRY_PAGE_SIZE, size)))
        if (mine !== generation) return
        rows.value = page.items || []
        nextCursor.value = page.nextCursor
        accept(page)
      } catch (caught) {
        if (mine === generation) error.value = fetchErrorMessage(caught, 'The registry could not be loaded.')
      } finally {
        if (mine === generation) loading.value = false
      }
    })()
    inflight = run
    await run
    if (inflight === run) inflight = null
  }

  /** Fetches pages until `needed` rows are loaded or the list ends (one request at a time). */
  const ensureLoaded = async (needed: number) => {
    while (rows.value.length < Math.min(needed, total.value) && nextCursor.value) {
      if (inflight) {
        await inflight
        continue
      }
      const mine = generation
      const cursor = nextCursor.value
      const run = (async () => {
        try {
          const page = await request(registryRequestSize(rows.value.length, needed), cursor)
          if (mine !== generation || cursor !== nextCursor.value) return
          rows.value = [...rows.value, ...(page.items || [])]
          nextCursor.value = page.nextCursor
          accept(page)
        } catch (caught) {
          if (mine === generation) {
            error.value = fetchErrorMessage(caught, 'More rows could not be loaded.')
            nextCursor.value = null // stop here; a reload starts again
          }
        }
      })()
      inflight = run
      await run
      if (inflight === run) inflight = null
      if (mine !== generation) return
    }
  }

  /** Refreshes counts only (one row): a change outside the loaded window can still move them. */
  const refreshCounts = async () => {
    const mine = generation
    try {
      const page = await request(1)
      if (mine === generation) accept(page)
    } catch {
      // Counts stay as they were; the next change or reload retries.
    }
  }

  /** Reacts to a coalesced hub change: refetch the loaded window when it concerns it, else the counts. */
  const applyChange = (change: InventoryChange) => {
    const loadedIds = new Set(rows.value.map(r => r.id))
    if (changeTouchesWindow(change, loadedIds)) return reload(Math.max(REGISTRY_PAGE_SIZE, rows.value.length))
    return refreshCounts()
  }

  const hasMore = computed(() => !!nextCursor.value)

  watch(() => JSON.stringify([toValue(filters), toValue(currency)]), () => {
    reload()
  })

  return { rows, total, rollups, kpis, loading, error, hasMore, pagedBy, reload, ensureLoaded, applyChange }
}
