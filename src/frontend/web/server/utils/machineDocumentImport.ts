import type { MachineDocumentImportItem } from '../../app/types/inventory'

/*
 * Machine document import (ChatGPT / LLM JSON transcripts, BOM text) for the backend's
 * `POST /api/v1/inventory/machine-import` (`MachineImportRequestDto`). The document parsing stays in
 * the BFF; the backend imports idempotently by external id (machines per organisation, parts per
 * machine), so every part gets an external id that is the same when the same document is imported
 * again: a repeated import updates the parts instead of duplicating them.
 */

/** One part of `MachineImportRequestDto.machines[].parts` (children: one level, no grandchildren). */
export interface MachineImportPart {
  externalId: string
  name: string
  category: 'Hardware' | 'Software'
  manufacturer?: string
  modelNumber?: string
  serialNumber?: string
  version?: string
  location?: string
  quantity: number
  children: MachineImportPart[]
}

/** One machine of `MachineImportRequestDto.machines`; `machineId` targets an existing machine. */
export interface MachineImportMachine {
  externalId: string
  machineId?: string
  name: string
  customIdentifier?: string
  machineType?: string
  serialNumber?: string
  plantId?: string
  parts: MachineImportPart[]
}

/** The backend's `MachineImportRequestDto`. */
export interface MachineImportRequest {
  dryRun: boolean
  source: string
  machines: MachineImportMachine[]
}

export type MachineImportAction = 'Create' | 'Update' | 'Unchanged'

/** The backend's `MachineImportResultDto` (the dry run answers the same shape). */
export interface MachineImportResult {
  dryRun: boolean
  machinesCreated: number
  machinesUpdated: number
  machinesUnchanged: number
  partsCreated: number
  partsUpdated: number
  partsUnchanged: number
  machines: Array<{
    externalId: string
    action: MachineImportAction
    machineId: string | null
    matchedBy: 'MachineId' | 'ExternalId' | null
    externalIdAdopted: boolean
    name: string
    parts: Array<{
      externalId: string
      parentExternalId: string | null
      action: MachineImportAction
      partId: string | null
      name: string
      category: string
    }>
  }>
}

/** Parts (children included) of one machine: the backend's `MachineImportService.MaxPartsPerMachine`. */
export const MACHINE_IMPORT_MAX_PARTS = 2000
/** Largest document (characters) the BFF parses for one import (~2 MB). */
export const MACHINE_IMPORT_MAX_DOCUMENT_CHARS = 2_000_000
/** How long the BFF waits for the backend import (one transaction for up to {@link MACHINE_IMPORT_MAX_PARTS} parts). */
export const MACHINE_IMPORT_TIMEOUT_MS = 120_000

/** Backend limits (`MachineImportService`): text fields 200 characters, source 64. */
const MAX_TEXT = 200
const MAX_SOURCE = 64
/** Length of one external-id segment; a child id is `<parent>/<child>`, so two segments stay under 200. */
const MAX_SEGMENT = 90

const text = (value: unknown): string | undefined => {
  if (value === null || value === undefined) return undefined
  // Control characters are rejected by the backend; collapse them (and runs of whitespace) to one space.
  // eslint-disable-next-line no-control-regex -- matching control characters is the point
  const s = String(value).replace(/[\u0000-\u001f\u007f\s]+/g, ' ').trim()
  return s ? s.slice(0, MAX_TEXT) : undefined
}

const categoryOf = (value: unknown, name?: string): 'Hardware' | 'Software' => {
  const v = String(value ?? '').toLowerCase()
  if (v) return v.includes('soft') ? 'Software' : 'Hardware'
  const n = String(name ?? '').toLowerCase()
  return n.includes('license') || n.includes('licence') || n.includes('runtime') || n.includes('twincat') ? 'Software' : 'Hardware'
}

const quantityOf = (value: unknown): number => {
  const n = Math.round(Number(value))
  return Number.isFinite(n) && n >= 1 ? Math.min(n, 1_000_000) : 1
}

function mapItem(raw: any, parent?: any): MachineDocumentImportItem {
  const name = text(raw?.name ?? raw?.description ?? raw?.partName) || 'Unknown Component'
  const children = raw?.childComponents ?? raw?.children ?? raw?.components
  return {
    externalId: text(raw?.externalId ?? raw?.id ?? raw?.partId),
    name,
    category: categoryOf(raw?.category ?? raw?.type, name),
    manufacturer: text(raw?.manufacturer ?? raw?.brand ?? raw?.oem ?? parent?.manufacturer) || '',
    modelNumber: text(raw?.modelNumber ?? raw?.model ?? raw?.partNumber ?? raw?.orderNumber),
    serialNumber: text(raw?.serialNumber ?? raw?.serial),
    version: text(raw?.version ?? raw?.firmware ?? raw?.firmwareVersion),
    quantity: quantityOf(raw?.quantity ?? raw?.qty),
    location: text(raw?.location ?? raw?.cabinet ?? raw?.slot),
    estimatedPriceEur: Number(raw?.estimatedPriceEur ?? raw?.priceEur ?? raw?.cost) || undefined,
    childComponents: !parent && Array.isArray(children) && children.length > 0
      ? children.map((c: any) => mapItem(c, raw))
      : undefined
  }
}

const FENCE = '```'

/**
 * The text of the first ```` ``` ```` / ```` ```json ```` block, or `undefined` without a closed one. Two `indexOf`
 * scans, linear in the input: the former regular expression (`\s*` and a lazy group over the same whitespace) took
 * cubic time on an unclosed fence followed by spaces and blocked the BFF's event loop (r10 D-1).
 */
function fencedBlock(content: string): string | undefined {
  const open = content.indexOf(FENCE)
  if (open < 0) return undefined
  let start = open + FENCE.length
  if (content.startsWith('json', start)) start += 'json'.length
  const close = content.indexOf(FENCE, start)
  return close < 0 ? undefined : content.slice(start, close)
}

/**
 * Parts listed in a machine document: JSON (an array, or `{ items | components | parts: [...] }`,
 * also inside a ```json fence of an LLM answer), otherwise BOM lines
 * `name | manufacturer | quantity | location` (`|`, `;` or `,` separated; `#` comments skipped).
 */
export function parseMachineDocument(content: string): MachineDocumentImportItem[] {
  const trimmed = (content || '').trim()
  if (!trimmed) return []
  const candidate = (fencedBlock(trimmed) ?? trimmed).trim()
  try {
    const parsed = JSON.parse(candidate)
    const list = Array.isArray(parsed) ? parsed : (parsed?.items || parsed?.components || parsed?.parts || [parsed])
    return (Array.isArray(list) ? list : []).filter(i => i && typeof i === 'object').map(i => mapItem(i))
  } catch {
    const items: MachineDocumentImportItem[] = []
    for (const line of trimmed.split('\n')) {
      const l = line.trim()
      if (!l || l.startsWith('#') || l.startsWith('```')) continue
      const [name, manufacturer, quantity, location] = l.split(/[|;,]/).map(s => s.trim())
      if (!name || !manufacturer) continue
      items.push(mapItem({ name, manufacturer, quantity, location }))
    }
    return items
  }
}

/** Lower-case, dash-separated, at most {@link MAX_SEGMENT} characters (`Beckhoff C6030-0060` -> `beckhoff-c6030-0060`). */
export function externalIdSegment(value: string): string {
  const slug = value.toLowerCase().normalize('NFKD').replace(/[̀-ͯ]/g, '')
    .replace(/[^a-z0-9.]+/g, '-').replace(/^-+|-+$/g, '')
  return (slug || 'part').slice(0, MAX_SEGMENT).replace(/-+$/, '')
}

/**
 * The id an item names itself (`externalId` / `id` in the document), else manufacturer + model (or
 * name); the manufacturer is left out when the model / name already starts with its first word
 * (`Innodisk 240GB SSD` by Innodisk -> `innodisk-240gb-ssd`).
 */
function baseKey(item: MachineDocumentImportItem): string {
  if (item.externalId) return item.externalId.slice(0, MAX_SEGMENT)
  const label = item.modelNumber || item.name
  const brand = (item.manufacturer || '').trim().split(/\s+/)[0] || ''
  const named = brand && label.toLowerCase().startsWith(brand.toLowerCase())
  return externalIdSegment([named ? '' : item.manufacturer, label].filter(Boolean).join(' '))
}

/**
 * Stable external ids for one level of parts: the item's own id, else derived from manufacturer and
 * model (or name); repeats get `-2`, `-3` ... in document order. Children are `<parent id>/<child key>`.
 * The same document always yields the same ids, so importing it again updates instead of duplicating.
 */
export function toImportParts(items: MachineDocumentImportItem[], parentId?: string): MachineImportPart[] {
  const seen = new Map<string, number>()
  return items.map((item) => {
    const key = baseKey(item)
    const n = (seen.get(key) ?? 0) + 1
    seen.set(key, n)
    const own = n === 1 ? key : `${key}-${n}`
    const externalId = (parentId ? `${parentId}/${own}` : own).slice(0, MAX_TEXT)
    const category = item.category === 'Software' ? 'Software' : 'Hardware'
    return {
      externalId,
      name: text(item.name) || 'Unknown Component',
      category,
      manufacturer: text(item.manufacturer),
      modelNumber: category === 'Hardware' ? text(item.modelNumber) : undefined,
      serialNumber: text(item.serialNumber),
      version: category === 'Software' ? text(item.version) : undefined,
      location: text(item.location),
      quantity: quantityOf(item.quantity),
      children: parentId ? [] : toImportParts(item.childComponents ?? [], externalId)
    }
  })
}

/** `source` as the backend stores it (a short tag, at most 64 characters). */
export function importSource(value: unknown): string {
  const s = String(value ?? '').toLowerCase().replace(/[^a-z0-9_-]+/g, '_').replace(/^_+|_+$/g, '')
  return (s || 'document').slice(0, MAX_SOURCE)
}

/** The `MachineImportRequestDto` for one machine and the parts of its document. */
export function buildMachineImportRequest(input: {
  machine: { externalId: string; machineId?: string; name: string; customIdentifier?: string; machineType?: string; serialNumber?: string; plantId?: string }
  items: MachineDocumentImportItem[]
  source?: string
  dryRun: boolean
}): MachineImportRequest {
  const m = input.machine
  return {
    dryRun: input.dryRun,
    source: importSource(input.source),
    machines: [{
      externalId: text(m.externalId) || '',
      ...(m.machineId ? { machineId: m.machineId } : {}),
      name: text(m.name) || '',
      customIdentifier: text(m.customIdentifier),
      machineType: text(m.machineType),
      serialNumber: text(m.serialNumber),
      plantId: text(m.plantId),
      parts: toImportParts(input.items)
    }]
  }
}

/** Number of parts including children. */
export const countImportParts = (parts: MachineImportPart[]) => parts.reduce((n, p) => n + 1 + p.children.length, 0)
