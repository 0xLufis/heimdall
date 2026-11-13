import type { H3Event } from 'h3'
import { createError } from 'h3'
import { backendFetch } from './backendFetch'
import { convertCurrency } from './partsInventoryStore'
import type { AssetTemplateDefinition, InventoryPart, MachineSparePartItem, SparePartsReportingSummary, Supplier } from '../../app/types/inventory'
import { asFetchError } from '../../app/utils/fetchError'

/**
 * Parts-inventory catalogues (suppliers, asset templates, machine spare-part policies) live in the
 * backend (`/api/v1/parts-catalogue`, organisation-scoped: own plus shared entries; writes
 * ComponentManagement). Entries keep the former BFF string ids as catalogue keys. Calls run as the
 * caller (`backendFetch`). Parts are still partly BFF-side, so the BFF adds what needs them: template
 * `instances` (backend parts linked by `templateUuid` plus BFF parts by key), the BFF parts check before a
 * template is deleted (the backend refuses templates with items itself), and spare coverage for parts
 * the backend does not know as inventory items.
 */

const BASE = 'parts-catalogue'

/** Catalogue keys: letters, digits, `.`, `_`, `:`, `-` (backend `PartsCatalogueRules.ValidateKey`). */
const KEY = /^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$/

/** The `:id` route value as a catalogue key, or 400. */
export function catalogueKey(id: unknown): string {
  const key = typeof id === 'string' ? decodeURIComponent(id).trim() : ''
  if (!KEY.test(key)) throw createError({ statusCode: 400, statusMessage: 'Invalid catalogue id.' })
  return key
}

/** Writable body of a template (no instances, timestamps or organisation): the backend binds the template itself. */
export function assetTemplateBody(t: Partial<AssetTemplateDefinition>): Record<string, unknown> {
  const { instances: _instances, uuid: _uuid, createdAt: _c, updatedAt: _u, organizationId: _o, ...rest } = t as Partial<AssetTemplateDefinition> & Record<string, unknown>
  return rest
}

// --- suppliers ---------------------------------------------------------------------------------

export const listSuppliers = (event: H3Event) => backendFetch<Supplier[]>(event, `${BASE}/suppliers`)
export const createSupplier = (event: H3Event, body: Partial<Supplier>) =>
  backendFetch<Supplier>(event, `${BASE}/suppliers`, { method: 'POST', body })
export const updateSupplier = (event: H3Event, id: string, body: Partial<Supplier>) =>
  backendFetch<Supplier>(event, `${BASE}/suppliers/${encodeURIComponent(id)}`, { method: 'PUT', body: { ...body, id } })
export const deleteSupplier = (event: H3Event, id: string) =>
  backendFetch(event, `${BASE}/suppliers/${encodeURIComponent(id)}`, { method: 'DELETE' })

// --- asset templates ---------------------------------------------------------------------------

export const listAssetTemplates = (event: H3Event) => backendFetch<AssetTemplateDefinition[]>(event, `${BASE}/asset-templates`)

/** One template, or null when the backend does not show it to the caller. */
export async function getAssetTemplate(event: H3Event, id: string): Promise<AssetTemplateDefinition | null> {
  try {
    return await backendFetch<AssetTemplateDefinition>(event, `${BASE}/asset-templates/${encodeURIComponent(id)}`)
  } catch (caught) {
    const err = asFetchError(caught)
    if (err?.statusCode === 404) return null
    throw caught
  }
}

export const createAssetTemplate = (event: H3Event, template: Partial<AssetTemplateDefinition>) =>
  backendFetch<AssetTemplateDefinition>(event, `${BASE}/asset-templates`, { method: 'POST', body: assetTemplateBody(template) })
export const patchAssetTemplate = (event: H3Event, id: string, updates: Partial<AssetTemplateDefinition>) =>
  backendFetch<AssetTemplateDefinition>(event, `${BASE}/asset-templates/${encodeURIComponent(id)}`, { method: 'PATCH', body: assetTemplateBody(updates) })
export const deleteAssetTemplate = (event: H3Event, id: string) =>
  backendFetch(event, `${BASE}/asset-templates/${encodeURIComponent(id)}`, { method: 'DELETE' })

/**
 * Reserves the next instance identifier of a template (`POST .../asset-templates/{id}/next-identifier`
 * -> `{ identifier, counter }`): one atomic increment in the backend, so concurrent intakes never get
 * the same number. An identifier that ends up unused leaves a gap.
 */
export const reserveAssetIdentifier = (event: H3Event, templateId: string) =>
  backendFetch<{ identifier: string; counter: number }>(event, `${BASE}/asset-templates/${encodeURIComponent(templateId)}/next-identifier`, { method: 'POST' })

/** Templates with the parts instantiated from each (`instances`). */
export function withInstances(templates: AssetTemplateDefinition[], partsOf: (template: AssetTemplateDefinition) => InventoryPart[]): AssetTemplateDefinition[] {
  return templates.map(t => ({ ...t, instances: partsOf(t) }))
}

/**
 * Parts of `template`: backend parts linked to its `uuid` (given the catalogue key as `templateId`)
 * followed by the BFF's legacy parts with its key.
 */
export function templateInstances(template: AssetTemplateDefinition, backendParts: InventoryPart[], bffParts: InventoryPart[]): InventoryPart[] {
  const linked = template.uuid ? backendParts.filter(p => p.templateUuid === template.uuid).map(p => ({ ...p, templateId: template.id })) : []
  return [...linked, ...bffParts]
}

// --- spare-part policies -----------------------------------------------------------------------

/** A backend policy: the calculated fields, and stock / coverage when its part is a backend inventory item. */
export type BackendSparePartPolicy = Omit<MachineSparePartItem, 'onHandSpares' | 'alternativeSparesAvailable' | 'coverageStatus' | 'totalHoldingValuationEur'> & {
  onHandSpares?: number | null
  alternativeSparesAvailable?: number | null
  coverageStatus?: MachineSparePartItem['coverageStatus'] | null
  totalHoldingValuationEur?: number | null
}

export const listSparePartPolicies = (event: H3Event, query: { machineId?: string; partId?: string } = {}) =>
  backendFetch<BackendSparePartPolicy[]>(event, `${BASE}/spare-part-policies`, { query })
export const getSparePartPolicy = (event: H3Event, id: string) =>
  backendFetch<BackendSparePartPolicy>(event, `${BASE}/spare-part-policies/${encodeURIComponent(id)}`)
export const createSparePartPolicy = (event: H3Event, body: Partial<MachineSparePartItem>) =>
  backendFetch<BackendSparePartPolicy>(event, `${BASE}/spare-part-policies`, { method: 'POST', body: sparePolicyBody(body) })
export const putSparePartPolicy = (event: H3Event, id: string, body: Partial<MachineSparePartItem>) =>
  backendFetch<BackendSparePartPolicy>(event, `${BASE}/spare-part-policies/${encodeURIComponent(id)}`, { method: 'PUT', body: sparePolicyBody({ ...body, id }) })
export const deleteSparePartPolicy = (event: H3Event, id: string) =>
  backendFetch(event, `${BASE}/spare-part-policies/${encodeURIComponent(id)}`, { method: 'DELETE' })

/** The policy fields the backend stores (calculated and stock fields are response-only). */
export function sparePolicyBody(p: Partial<MachineSparePartItem>): Record<string, unknown> {
  const {
    effectiveMinQuantity: _e, requiredSparesCalculated: _r, onHandSpares: _o, alternativeSparesAvailable: _a,
    coverageStatus: _c, totalHoldingValuationEur: _t, ...rest
  } = p as Record<string, unknown>
  delete rest.organizationId
  delete rest.updatedAt
  return rest
}

/** Spares on the shelf for a BFF part id (working parts' quantity), or null when the BFF has no such part. */
export type SparesOnHand = (partId: string) => number | null

/**
 * The policy with stock and coverage: the backend's when it knew the part, otherwise from the BFF
 * parts (`onHandOf`), with the backend's `requiredSparesCalculated` and the same rule
 * (`SparePartPolicyDto.WithCoverage`); zero stock when neither knows the part.
 */
export function withCoverage(p: BackendSparePartPolicy, onHandOf: SparesOnHand): MachineSparePartItem {
  const required = p.requiredSparesCalculated ?? 1
  if (p.coverageStatus && typeof p.onHandSpares === 'number') {
    return {
      ...p,
      requiredSparesCalculated: required,
      onHandSpares: p.onHandSpares,
      alternativeSparesAvailable: p.alternativeSparesAvailable ?? 0,
      coverageStatus: p.coverageStatus,
      totalHoldingValuationEur: p.totalHoldingValuationEur ?? p.onHandSpares * (p.unitPriceEur ?? 0)
    }
  }
  const onHand = onHandOf(p.partId) ?? 0
  const alternatives = (p.alternatePartIds ?? []).reduce((sum, id) => sum + (onHandOf(id) ?? 0), 0)
  const coverageStatus: MachineSparePartItem['coverageStatus'] = onHand >= required
    ? (onHand > required * 1.5 ? 'surplus' : 'covered')
    : onHand + alternatives >= required ? 'covered'
      : onHand + alternatives === 0 ? 'critical'
        : 'shortage'
  return {
    ...p,
    requiredSparesCalculated: required,
    onHandSpares: onHand,
    alternativeSparesAvailable: alternatives,
    coverageStatus,
    totalHoldingValuationEur: onHand * (p.unitPriceEur ?? 0)
  }
}

/** Totals of a policy list, with the valuation in HUF / USD / GBP. */
export function sparePartsReporting(list: MachineSparePartItem[]): SparePartsReportingSummary {
  const totalHoldingValuationEur = list.reduce((acc, s) => acc + (s.totalHoldingValuationEur || 0), 0)
  return {
    totalDefinedSpareParts: list.length,
    totalCovered: list.filter(s => s.coverageStatus === 'covered' || s.coverageStatus === 'surplus').length,
    totalShortages: list.filter(s => s.coverageStatus === 'shortage').length,
    criticalShortages: list.filter(s => s.coverageStatus === 'critical').length,
    totalHoldingValuationEur,
    currencyConversions: {
      HUF: convertCurrency(totalHoldingValuationEur, 'HUF'),
      USD: convertCurrency(totalHoldingValuationEur, 'USD'),
      GBP: convertCurrency(totalHoldingValuationEur, 'GBP')
    }
  }
}

// --- import ------------------------------------------------------------------------------------

export interface PartsCatalogueImport {
  suppliers?: Partial<Supplier>[]
  templates?: Partial<AssetTemplateDefinition>[]
  sparePartsPolicies?: Partial<MachineSparePartItem>[]
}

/** Most entries per section of one import (backend `PartsCatalogueRules.MaxImportCount`). */
export const MAX_CATALOGUE_IMPORT = 1000

export function importPartsCatalogue(event: H3Event, body: PartsCatalogueImport, organizationId?: string) {
  for (const [name, list] of Object.entries(body)) {
    if (Array.isArray(list) && list.length > MAX_CATALOGUE_IMPORT) {
      throw createError({ statusCode: 400, statusMessage: `At most ${MAX_CATALOGUE_IMPORT} ${name} per import.` })
    }
  }
  return backendFetch(event, `${BASE}/import`, {
    method: 'POST',
    query: organizationId ? { organizationId } : undefined,
    body: {
      suppliers: body.suppliers ?? [],
      templates: (body.templates ?? []).map(t => assetTemplateBody(t)),
      sparePartsPolicies: (body.sparePartsPolicies ?? []).map(sparePolicyBody)
    }
  })
}
