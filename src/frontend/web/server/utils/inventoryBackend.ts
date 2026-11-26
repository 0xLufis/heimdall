import type { H3Event } from 'h3'
import { createError } from 'h3'
import type { InventoryPart, PartAuditAction, PartAuditRecord, PartLifecycleCondition, PartPlacement, PartUsageCostCenter } from '../../app/types/inventory'
import { backendFetch } from './backendFetch'

/**
 * Thin mapping between the backend inventory (`/api/v1/inventory/...`, `BaseInventoryItem`
 * JSON) and the inventory page's `InventoryPart`. The registry reads and writes the backend
 * only; nothing is cached or stored here.
 *
 * Backend fields used: id, name (identifier), displayName, itemType, serialNumber,
 * storageLocation, equipmentStatus, condition, isStockItem, stockQuantity, minStockThreshold,
 * costInHUF, technology, manufacturer, supplier, organizationId, machineId / machine, metadata,
 * templateId (the catalogue template's uuid, as `templateUuid`), createdAt, updatedAt. Stock movements and lifecycle changes go through the backend's usage ledger
 * (`POST /api/v1/inventory/{id}/{use,restock,serialize,lifecycle}`, `GET .../usage`). The backend
 * has no wear / resell price; those fields are left at the purchase price.
 */

export interface BackendInventoryItem {
  id: string
  name?: string | null
  displayName?: string | null
  itemType?: string | null
  serialNumber?: string | null
  storageLocation?: string | null
  equipmentStatus?: string | null
  /** New, Used, Refurbished, Donor, Obsolete, Scrap. */
  condition?: string | null
  createdAt?: string | null
  updatedAt?: string | null
  isStockItem?: boolean | null
  stockQuantity?: number | null
  minStockThreshold?: number | null
  costInHUF?: number | null
  purchaseDate?: string | null
  technology?: string | null
  organizationId?: string | null
  manufacturer?: { id?: string; name?: string } | null
  supplier?: { id?: string; name?: string } | null
  machineId?: string | null
  machine?: { id?: string; name?: string; customIdentifier?: string | null; groupId?: string | null } | null
  metadata?: Record<string, unknown> | null
  /** Uuid of the catalogue template the item was logged from (`inventory_items.template_id`). */
  templateId?: string | null
}

/** Same rates the page uses for display (EUR base). */
/** HUF per EUR: the backend stores costs in HUF. */
const HUF_PER_EUR = 400
export const EUR_RATES: Record<string, number> = { EUR: 1, USD: 1.08, GBP: 0.86, HUF: HUF_PER_EUR }

const SOFTWARE_TYPES = new Set(['softwareasset', 'softwarecomponent'])
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

export const isBackendId = (id: string) => GUID.test(id)

const text = (value: unknown) => (typeof value === 'string' && value.trim() ? value.trim() : undefined)

/** Stations are inventory rows in the backend too, but they belong to the machines page. */
export const isRegistryItem = (raw: BackendInventoryItem) => String(raw?.itemType || '').toLowerCase() !== 'machine'

export function toInventoryPart(raw: BackendInventoryItem, currency = 'EUR'): InventoryPart {
  const isStock = !!raw.isStockItem
  const status = String(raw.equipmentStatus || '')
  const metadata = (raw.metadata || {}) as Record<string, unknown>
  const quantity = isStock ? Number(raw.stockQuantity ?? 0) : 1
  const minQuantity = isStock ? Number(raw.minStockThreshold ?? 0) : 0
  // To the cent: the backend stores HUF (EUR x 400), so 12.50 EUR is 5000 HUF and reads back as 12.50, not 13.
  const priceEur = raw.costInHUF ? Math.round((raw.costInHUF / HUF_PER_EUR) * 100) / 100 : 0
  const rate = EUR_RATES[currency] ?? 1
  const machineLabel = text(raw.machine?.customIdentifier) || text(raw.machine?.name)

  return {
    id: raw.id,
    // The owner as stored (null = shared, read-only for organisation users: rowChangeRefusal in the web app).
    ...(raw.organizationId !== undefined ? { organizationId: raw.organizationId ?? null } : {}),
    customIdentifier: text(raw.name) || raw.id,
    ...(raw.templateId ? { templateUuid: raw.templateId } : {}),
    name: text(raw.displayName) || text(raw.name) || raw.id,
    displayName: text(raw.displayName),
    category: SOFTWARE_TYPES.has(String(raw.itemType || '').toLowerCase()) ? 'Software' : 'Hardware',
    subCategory: text(metadata.partClass) || text(metadata.consumableClass) || text(raw.technology) || text(raw.itemType),
    trackingType: isStock ? 'bulk' : 'serialized',
    condition: toPartCondition(raw.condition, status),
    operationalState: status === 'UnderRepair' ? 'in_service' : status === 'Decommissioned' || status === 'Scrapped' ? 'broken' : 'working',
    manufacturer: { id: raw.manufacturer?.id, name: text(raw.manufacturer?.name) || 'Unknown' },
    supplier: raw.supplier ? { id: raw.supplier.id, name: text(raw.supplier.name) || 'Unknown' } : undefined,
    owner: { type: 'organization', id: raw.organizationId || '', name: raw.organizationId || 'Plant' },
    location: text(raw.storageLocation) || machineLabel || '',
    priceEur,
    customCurrency: currency,
    priceCustomCurrency: Math.round(priceEur * rate * 100) / 100,
    estimatedResellPriceEur: priceEur,
    quantity,
    minQuantity,
    effectiveMinQuantity: minQuantity,
    stockAlertStatus: !isStock ? 'optimal' : quantity <= 0 ? 'out_of_stock' : quantity <= minQuantity ? 'low_stock' : 'optimal',
    isMachineLinked: !!raw.machineId,
    placement: partPlacement(raw.machineId, status),
    linkedMachineId: raw.machineId || undefined,
    linkedMachineName: machineLabel,
    serialNumber: text(raw.serialNumber),
    tags: [text(raw.technology), text(raw.itemType)].filter((t): t is string => !!t),
    createdAt: raw.createdAt || raw.purchaseDate || '',
    updatedAt: raw.updatedAt || ''
  }
}

/** Backend condition → page condition (Refurbished reads as used); rows without one: from the status. */
export function toPartCondition(condition: string | null | undefined, equipmentStatus = ''): PartLifecycleCondition {
  const c = String(condition || '').toLowerCase()
  if (c === 'new' || c === 'used' || c === 'donor' || c === 'obsolete' || c === 'scrap') return c
  if (c === 'refurbished') return 'used'
  return equipmentStatus === 'InStorage' || !equipmentStatus ? 'new' : 'used'
}

export function summarizeParts(parts: InventoryPart[], currency = 'EUR') {
  const total = parts.reduce((sum, p) => sum + p.priceEur * (p.trackingType === 'bulk' ? Math.max(p.quantity, 0) : 1), 0)
  const count = (pred: (p: InventoryPart) => boolean) => parts.filter(pred).length
  return {
    totalPartsCount: parts.length,
    bulkCount: count(p => p.trackingType === 'bulk'),
    serializedCount: count(p => p.trackingType === 'serialized'),
    workingCount: count(p => p.operationalState === 'working'),
    inServiceCount: count(p => p.operationalState === 'in_service'),
    evaluationCount: count(p => p.operationalState === 'evaluation'),
    brokenCount: count(p => p.operationalState === 'broken'),
    newConditionCount: count(p => p.condition === 'new'),
    usedConditionCount: count(p => p.condition === 'used'),
    donorConditionCount: count(p => p.condition === 'donor'),
    obsoleteConditionCount: count(p => p.condition === 'obsolete'),
    scrapConditionCount: count(p => p.condition === 'scrap'),
    lowStockAlertCount: count(p => p.stockAlertStatus === 'low_stock'),
    outOfStockAlertCount: count(p => p.stockAlertStatus === 'out_of_stock'),
    totalWarehouseValuationEur: total,
    totalWarehouseValuationConverted: Math.round(total * (EUR_RATES[currency] ?? 1))
  }
}

/**
 * Where an item is, as the registry's placement filter sees it (the backend's rule): linked to a machine
 * or marked InMachine is `in_machine` (the link wins over a stale status); otherwise in storage (or no
 * status) is `in_stock`; anything else (workshop repair, decommissioned, scrapped) is `elsewhere`.
 */
export function partPlacement(machineId: string | null | undefined, equipmentStatus: string): PartPlacement {
  if (machineId || equipmentStatus === 'InMachine') return 'in_machine'
  if (equipmentStatus === 'InStorage' || !equipmentStatus) return 'in_stock'
  return 'elsewhere'
}

export interface PartListFilters {
  category?: string
  placement?: string
  trackingType?: string
  condition?: string
  operationalState?: string
  stockAlert?: string
  search?: string
}

export function filterParts(parts: InventoryPart[], filters: PartListFilters): InventoryPart[] {
  const q = (filters.search || '').trim().toLowerCase()
  return parts.filter(p =>
    (!filters.category || p.category.toLowerCase() === filters.category.toLowerCase()) &&
    (!filters.trackingType || p.trackingType === filters.trackingType) &&
    (!filters.condition || p.condition === filters.condition) &&
    (!filters.operationalState || p.operationalState === filters.operationalState) &&
    (!filters.stockAlert || p.stockAlertStatus === filters.stockAlert) &&
    (!filters.placement || p.placement === filters.placement) &&
    (!q || [p.name, p.customIdentifier, p.serialNumber, p.location, p.manufacturer.name].some(v => v && v.toLowerCase().includes(q)))
  )
}

/** Registry rows: serialized parts and software (`/inventory/parts`) plus bulk stock (`/inventory/stock`). */
export async function loadBackendParts(event: H3Event): Promise<BackendInventoryItem[]> {
  const [parts, stock] = await Promise.all([
    backendFetch<BackendInventoryItem[]>(event, 'inventory/parts'),
    backendFetch<BackendInventoryItem[]>(event, 'inventory/stock')
  ])
  const seen = new Set<string>()
  return [...(stock || []), ...(parts || [])].filter((item) => {
    if (!item?.id || seen.has(item.id) || !isRegistryItem(item)) return false
    seen.add(item.id)
    return true
  })
}

export async function loadBackendPart(event: H3Event, id: string): Promise<BackendInventoryItem> {
  if (!isBackendId(id)) throw createError({ statusCode: 404, statusMessage: `Part "${id}" not found.` })
  return backendFetch<BackendInventoryItem>(event, `inventory/${encodeURIComponent(id)}`)
}

/** Body for `POST /api/v1/inventory` from an intake form. Manufacturer / supplier ids are resolved by the caller. */
export function toBackendCreatePayload(part: Partial<InventoryPart> & Record<string, any>, refs: { manufacturerId?: string; supplierId?: string } = {}) {
  const isStock = part.trackingType === 'bulk' || part.isStockItem === true
  const priceEur = Number(part.priceEur)
  return {
    itemType: part.category === 'Software' ? 'SoftwareAsset' : 'HardwareComponent',
    name: text(part.customIdentifier) || text(part.name) || `PART-${Date.now()}`,
    displayName: text(part.displayName) || text(part.name),
    serialNumber: text(part.serialNumber),
    storageLocation: text(part.location),
    technology: text(part.subCategory) || text(part.technology),
    isStockItem: isStock,
    stockQuantity: isStock ? Math.max(0, Math.round(Number(part.quantity ?? 0))) : null,
    minStockThreshold: isStock ? Math.max(0, Math.round(Number(part.minQuantity ?? 0))) : null,
    costInHUF: Number.isFinite(priceEur) && priceEur > 0 ? Math.round(priceEur * HUF_PER_EUR) : null,
    manufacturerId: refs.manufacturerId,
    supplierId: refs.supplierId,
    // The catalogue template (key) the part is logged from; the backend stores the link (template_id).
    templateId: text(part.templateId),
    equipmentStatus: 'InStorage'
  }
}

/** Body for `PUT /api/v1/inventory/{id}`: only the fields the backend can update. */
export function toBackendUpdatePayload(updates: Partial<InventoryPart> & Record<string, any>, isStock: boolean) {
  const body: Record<string, unknown> = {}
  if (text(updates.customIdentifier)) body.name = text(updates.customIdentifier)
  if (updates.name !== undefined || updates.displayName !== undefined) body.displayName = text(updates.displayName) || text(updates.name) || null
  if (updates.location !== undefined) body.storageLocation = text(updates.location) || null
  if (updates.serialNumber !== undefined) body.serialNumber = text(updates.serialNumber) || null
  if (updates.subCategory !== undefined) body.technology = text(updates.subCategory) || null
  if (isStock && updates.quantity !== undefined && Number.isFinite(Number(updates.quantity))) body.stockQuantity = Math.max(0, Math.round(Number(updates.quantity)))
  if (isStock && updates.minQuantity !== undefined && Number.isFinite(Number(updates.minQuantity))) body.minStockThreshold = Math.max(0, Math.round(Number(updates.minQuantity)))
  if (updates.manufacturer !== undefined) {
    const m = updates.manufacturer as unknown
    // A name (created when unknown) or null to clear; the backend resolves it like on intake.
    body.manufacturer = typeof m === 'string' ? text(m) ?? null : text((m as { name?: string } | null)?.name) ?? null
  }
  return body
}

/**
 * Why an edit cannot be stored as sent, or null. The edit route stores only the fields
 * {@link toBackendUpdatePayload} maps; a condition change goes through a lifecycle transition
 * (`POST .../lifecycle`, booked in the usage ledger). The route used to drop a changed `condition` and answer
 * success, so "Scrap" read "Asset updated" while the part stayed "New" (review r10): it is refused instead.
 */
export function unstorableEditChange(updates: Record<string, unknown>, existing: BackendInventoryItem): string | null {
  if (updates.condition !== undefined && updates.condition !== null) {
    const current = toPartCondition(existing.condition, String(existing.equipmentStatus || ''))
    if (String(updates.condition).toLowerCase() !== current) {
      return 'The condition changes only through a lifecycle transition (donor, decommission or scrap); nothing was saved.'
    }
  }
  return null
}

/** Cost centre of a stock movement, in the backend's `InventoryMovementRequestDto` shape. */
export function movementCostCenter(cc: PartUsageCostCenter) {
  return {
    prodLine: text(cc.prodLine) ?? null,
    project: text(cc.project) ?? null,
    department: text(cc.department) ?? null,
    technician: text(cc.technician) ?? null,
    notes: text(cc.notes) ?? null
  }
}

/** The page's lifecycle targets as backend `{ condition, equipmentStatus }` (`POST /inventory/{id}/lifecycle`). */
export const LIFECYCLE_TRANSITIONS: Record<string, { condition: string; equipmentStatus?: string }> = {
  in_machine: { condition: 'Used', equipmentStatus: 'InMachine' },
  removed_from_machine: { condition: 'Used', equipmentStatus: 'InStorage' },
  decommissioned: { condition: 'Obsolete', equipmentStatus: 'Decommissioned' },
  donor: { condition: 'Donor' },
  scrap: { condition: 'Scrap', equipmentStatus: 'Scrapped' }
}

/** A backend `InventoryMovementResultDto`. */
export interface BackendMovementResult {
  item: BackendInventoryItem
  record: BackendUsageRecord
  serializedItem?: BackendInventoryItem | null
}

/** A backend usage-ledger row (`InventoryUsageRecord`). */
export interface BackendUsageRecord {
  id: string
  inventoryItemId: string
  kind: string
  quantityDelta: number
  quantityAfter?: number | null
  serializedItemId?: string | null
  condition?: string | null
  productionLine?: string | null
  project?: string | null
  department?: string | null
  technician?: string | null
  ticketId?: string | null
  machineId?: string | null
  notes?: string | null
  performedBy: string
  performedAt: string
}

const LEDGER_ACTIONS: Record<string, PartAuditAction> = {
  consume: 'use_part',
  restock: 'restock',
  adjust: 'stock_adjust',
  serialize: 'serialize_on_use',
  lifecycle: 'condition_update'
}

/** A ledger row as the audit drawer's record; `part` names it when known. */
export function toPartAuditRecord(r: BackendUsageRecord, part?: { customIdentifier?: string; name?: string }): PartAuditRecord {
  const costCenter: PartUsageCostCenter = {}
  if (r.productionLine) costCenter.prodLine = r.productionLine
  if (r.project) costCenter.project = r.project
  if (r.department) costCenter.department = r.department
  if (r.technician) costCenter.technician = r.technician
  const hasCostCenter = Object.keys(costCenter).length > 0
  return {
    id: r.id,
    partId: r.inventoryItemId,
    partIdentifier: part?.customIdentifier || r.inventoryItemId,
    partName: part?.name || part?.customIdentifier || r.inventoryItemId,
    action: LEDGER_ACTIONS[String(r.kind || '').toLowerCase()] ?? 'stock_adjust',
    timestamp: r.performedAt,
    actorId: r.performedBy,
    actorName: r.performedBy,
    quantityDelta: r.quantityDelta,
    ...(hasCostCenter ? { costCenter } : {}),
    newState: {
      ...(r.quantityAfter !== undefined && r.quantityAfter !== null ? { quantity: r.quantityAfter } : {}),
      ...(r.condition ? { condition: r.condition } : {}),
      ...(r.machineId ? { machineId: r.machineId } : {}),
      ...(r.serializedItemId ? { serializedItemId: r.serializedItemId } : {}),
      ...(r.ticketId ? { ticketId: r.ticketId } : {})
    },
    ...(r.notes ? { notes: r.notes } : {})
  }
}

/** Using a part needs at least one of production line, project or department. */
export function requireCostCenter(costCenter: PartUsageCostCenter | undefined | null): PartUsageCostCenter {
  const cc = costCenter || {}
  if (![cc.prodLine, cc.project, cc.department].some(v => v && String(v).trim())) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Mandatory cost center tagging required: specify at least one of Production Line (prodLine), Project (project), or Department (department).'
    })
  }
  return cc
}
