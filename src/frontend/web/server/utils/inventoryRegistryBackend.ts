import type { H3Event } from 'h3'
import { createError } from 'h3'
import type { InventoryPart } from '../../app/types/inventory'
import { asFetchError } from '../../app/utils/fetchError'
import { backendFetch } from './backendFetch'
import { EUR_RATES, filterParts, loadBackendParts, summarizeParts, toInventoryPart, type BackendInventoryItem } from './inventoryBackend'

/**
 * The parts registry a page at a time: `GET /api/inventory/registry` -> backend
 * `GET /api/v1/inventory/registry` (filters, sort, keyset cursor, rollups in SQL), rows mapped to the
 * page's `InventoryPart`. A backend without the endpoint (older deployments) is served by paging the
 * merged parts + stock lists here with the same contract and an offset cursor, so the page works
 * against either.
 */

/** Rows per page when the caller names none; the backend's default too. */
export const REGISTRY_PAGE_SIZE = 100
/** Largest page; the backend's limit too. */
export const REGISTRY_MAX_PAGE_SIZE = 500
/** HUF per EUR (the backend stores costs in HUF). */
const HUF_PER_EUR = EUR_RATES.HUF ?? 400

export const REGISTRY_SORTS = ['identifier', 'name', 'manufacturer', 'location', 'stock', 'price'] as const
export type RegistrySort = typeof REGISTRY_SORTS[number]

export interface RegistryQuery {
  limit: number
  cursor?: string
  sort: RegistrySort
  dir: 'asc' | 'desc'
  q?: string
  category?: string
  trackingType?: string
  stockAlert?: string
  condition?: string
  operationalState?: string
  /** `in_stock` or `in_machine` (see `partPlacement`); unset: every placement. */
  placement?: string
}

export interface RegistryRollups {
  all: number
  optimal: number
  lowStock: number
  outOfStock: number
  serialized: number
  bulk: number
}

export interface RegistryPage {
  items: InventoryPart[]
  nextCursor: string | null
  total: number
  rollups: RegistryRollups
  kpis: ReturnType<typeof summarizeParts>
  /** Who paged: the backend (`GET /api/v1/inventory/registry`) or the BFF over the full lists (older backend). */
  pagedBy: 'backend' | 'bff'
}

/** The backend's `InventoryRegistryRowDto`. */
export interface BackendRegistryRow {
  id: string
  name: string
  displayName?: string | null
  itemType: string
  isStockItem: boolean
  stockQuantity?: number | null
  minStockThreshold?: number | null
  costInHUF?: number | null
  manufacturerName?: string | null
  storageLocation?: string | null
  serialNumber?: string | null
  condition?: string | null
  equipmentStatus?: string | null
  technology?: string | null
  machineId?: string | null
  machineLabel?: string | null
  organizationId?: string | null
  createdAt?: string | null
  updatedAt?: string | null
}

interface BackendRegistryPage {
  items: BackendRegistryRow[]
  nextCursor?: string | null
  total: number
  rollups: RegistryRollups
  kpis: {
    totalPartsCount: number
    bulkCount: number
    serializedCount: number
    workingCount: number
    inServiceCount: number
    brokenCount: number
    newConditionCount: number
    usedConditionCount: number
    donorConditionCount: number
    obsoleteConditionCount: number
    scrapConditionCount: number
    lowStockAlertCount: number
    outOfStockAlertCount: number
    totalValuationHuf: number
  }
}

const text = (value: unknown) => (typeof value === 'string' && value.trim() ? value.trim() : undefined)

/** Reads and validates the route's query (unknown sort / direction fall back to the defaults). */
export function parseRegistryQuery(query: Record<string, unknown>): RegistryQuery {
  const limit = Math.min(REGISTRY_MAX_PAGE_SIZE, Math.max(1, Math.floor(Number(query.limit) || REGISTRY_PAGE_SIZE)))
  const sort = (REGISTRY_SORTS as readonly string[]).includes(String(query.sort)) ? query.sort as RegistrySort : 'identifier'
  const dir = query.dir === 'desc' ? 'desc' : 'asc'
  const facet = (value: unknown) => {
    const v = text(value)
    return v && v.toLowerCase() !== 'all' ? v.toLowerCase() : undefined
  }
  return {
    limit,
    cursor: text(query.cursor),
    sort,
    dir,
    q: text(query.q)?.slice(0, 200),
    category: facet(query.category),
    trackingType: facet(query.trackingType),
    stockAlert: facet(query.stockAlert),
    condition: facet(query.condition),
    operationalState: facet(query.operationalState),
    placement: facet(query.placement)
  }
}

/** A backend registry row as the page's part (the detail view loads the whole item). */
export function registryRowToPart(row: BackendRegistryRow, currency = 'EUR'): InventoryPart {
  const raw: BackendInventoryItem = {
    id: row.id,
    name: row.name,
    displayName: row.displayName,
    itemType: row.itemType,
    serialNumber: row.serialNumber,
    storageLocation: row.storageLocation,
    equipmentStatus: row.equipmentStatus,
    condition: row.condition,
    isStockItem: row.isStockItem,
    stockQuantity: row.stockQuantity,
    minStockThreshold: row.minStockThreshold,
    costInHUF: row.costInHUF,
    technology: row.technology,
    organizationId: row.organizationId,
    manufacturer: row.manufacturerName ? { name: row.manufacturerName } : null,
    machineId: row.machineId,
    machine: row.machineLabel ? { customIdentifier: row.machineLabel } : null,
    createdAt: row.createdAt,
    updatedAt: row.updatedAt
  }
  return toInventoryPart(raw, currency)
}

/** The backend's HUF KPIs in the page's shape (`summarizeParts`). */
export function registryKpis(k: BackendRegistryPage['kpis'], currency = 'EUR'): ReturnType<typeof summarizeParts> {
  const eur = Math.round((Number(k.totalValuationHuf) || 0) / HUF_PER_EUR)
  return {
    totalPartsCount: k.totalPartsCount,
    bulkCount: k.bulkCount,
    serializedCount: k.serializedCount,
    workingCount: k.workingCount,
    inServiceCount: k.inServiceCount,
    evaluationCount: 0,
    brokenCount: k.brokenCount,
    newConditionCount: k.newConditionCount,
    usedConditionCount: k.usedConditionCount,
    donorConditionCount: k.donorConditionCount,
    obsoleteConditionCount: k.obsoleteConditionCount,
    scrapConditionCount: k.scrapConditionCount,
    lowStockAlertCount: k.lowStockAlertCount,
    outOfStockAlertCount: k.outOfStockAlertCount,
    totalWarehouseValuationEur: eur,
    totalWarehouseValuationConverted: Math.round(eur * (EUR_RATES[currency] ?? 1))
  }
}

/**
 * True when the backend has no registry endpoint: 404 / 405, or the 400 an older backend's
 * `GET inventory/{id}` answers because "registry" is no GUID.
 */
export function isMissingRegistryEndpoint(caught: unknown): boolean {
  const err = asFetchError(caught)
  const status = err.statusCode ?? err.response?.status
  if (status === 404 || status === 405) return true
  const errors = (err.data as { data?: { errors?: Record<string, unknown> }; errors?: Record<string, unknown> } | undefined)
  const fields = errors?.errors ?? errors?.data?.errors
  return status === 400 && !!fields && Object.keys(fields).some(k => k.toLowerCase() === 'id')
}

/** One page from the backend, or from the BFF's own paging when the backend predates the endpoint. */
export async function loadRegistryPage(event: H3Event, query: RegistryQuery, currency = 'EUR'): Promise<RegistryPage> {
  // An offset cursor came from the BFF's own paging: keep paging that way.
  if (query.cursor?.startsWith(OFFSET_CURSOR_PREFIX)) return pageInBff(event, query, currency)
  let page: BackendRegistryPage
  try {
    page = await backendFetch<BackendRegistryPage>(event, 'inventory/registry', {
      query: {
        limit: query.limit,
        cursor: query.cursor,
        sort: query.sort,
        dir: query.dir,
        q: query.q,
        category: query.category,
        trackingType: query.trackingType,
        stockAlert: query.stockAlert,
        condition: query.condition,
        operationalState: query.operationalState,
        placement: query.placement
      }
    })
  } catch (caught) {
    if (isMissingRegistryEndpoint(caught) && !query.cursor) return pageInBff(event, query, currency)
    throw caught
  }
  return {
    items: (page.items || []).map(row => registryRowToPart(row, currency)),
    nextCursor: page.nextCursor ?? null,
    total: page.total,
    rollups: page.rollups,
    kpis: registryKpis(page.kpis, currency),
    pagedBy: 'backend'
  }
}

const OFFSET_CURSOR_PREFIX = 'bff.'

const collator = new Intl.Collator('en', { sensitivity: 'base', numeric: true })

function sortValue(part: InventoryPart, sort: RegistrySort): string | number {
  switch (sort) {
    case 'name': return part.displayName || part.name || ''
    case 'manufacturer': return part.manufacturer?.name || ''
    case 'location': return part.location || ''
    case 'stock': return part.quantity
    case 'price': return part.priceEur
    default: return part.customIdentifier || ''
  }
}

/** Sorts, filters and counts parts the way the backend does; exported for tests. */
export function pageParts(parts: InventoryPart[], query: RegistryQuery, offset: number): Omit<RegistryPage, 'kpis' | 'pagedBy'> {
  const withoutFacets = filterParts(parts, {
    category: query.category,
    condition: query.condition,
    operationalState: query.operationalState,
    placement: query.placement,
    search: query.q
  })
  const filtered = filterParts(withoutFacets, { trackingType: query.trackingType, stockAlert: query.stockAlert })
  const sign = query.dir === 'desc' ? -1 : 1
  const sorted = [...filtered].sort((a, b) => {
    const x = sortValue(a, query.sort)
    const y = sortValue(b, query.sort)
    const primary = typeof x === 'number' && typeof y === 'number' ? x - y : collator.compare(String(x), String(y))
    return sign * (primary || (a.id < b.id ? -1 : a.id > b.id ? 1 : 0))
  })
  const end = offset + query.limit
  return {
    items: sorted.slice(offset, end),
    nextCursor: end < sorted.length ? `${OFFSET_CURSOR_PREFIX}${end}` : null,
    total: filtered.length,
    rollups: {
      all: withoutFacets.length,
      optimal: withoutFacets.filter(p => p.stockAlertStatus === 'optimal').length,
      lowStock: withoutFacets.filter(p => p.stockAlertStatus === 'low_stock').length,
      outOfStock: withoutFacets.filter(p => p.stockAlertStatus === 'out_of_stock').length,
      serialized: withoutFacets.filter(p => p.trackingType === 'serialized').length,
      bulk: withoutFacets.filter(p => p.trackingType === 'bulk').length
    }
  }
}

async function pageInBff(event: H3Event, query: RegistryQuery, currency: string): Promise<RegistryPage> {
  const offset = query.cursor ? Number(query.cursor.slice(OFFSET_CURSOR_PREFIX.length)) : 0
  if (!Number.isInteger(offset) || offset < 0) throw createError({ statusCode: 400, statusMessage: 'The cursor is not valid.' })
  const parts = (await loadBackendParts(event)).map(raw => toInventoryPart(raw, currency))
  return { ...pageParts(parts, query, offset), kpis: summarizeParts(parts, currency), pagedBy: 'bff' }
}
