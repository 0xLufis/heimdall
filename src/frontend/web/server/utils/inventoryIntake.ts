import type { H3Event } from 'h3'
import { backendFetch } from './backendFetch'
import { toBackendCreatePayload, toInventoryPart, type BackendInventoryItem } from './inventoryBackend'
import { reserveAssetIdentifier } from './partsCatalogueBackend'

type NamedRef = { id: string; name: string }

const findId = (refs: NamedRef[], value: unknown) => {
  const name = typeof value === 'object' && value ? (value as { name?: string }).name : value
  const wanted = String(name || '').trim().toLowerCase()
  return wanted ? refs.find(r => String(r.name || '').toLowerCase() === wanted)?.id : undefined
}

/**
 * The part's identifier: its own, or for a part logged from a catalogue template the template's next
 * instance identifier, reserved atomically in the backend (`IPC-0042`). Empty without either.
 */
export async function intakeIdentifier(event: H3Event, part: Record<string, any>): Promise<string | undefined> {
  const own = typeof part.customIdentifier === 'string' ? part.customIdentifier.trim() : ''
  if (own) return own
  const templateId = typeof part.templateId === 'string' ? part.templateId.trim() : ''
  if (!templateId) return undefined
  return (await reserveAssetIdentifier(event, templateId)).identifier
}

/** Creates one part through `POST /api/v1/inventory`; manufacturer / supplier are matched by name. */
export async function createBackendPart(event: H3Event, part: Record<string, any>, refs: { manufacturers: NamedRef[]; suppliers: NamedRef[] }) {
  const customIdentifier = await intakeIdentifier(event, part)
  if (customIdentifier) part = { ...part, customIdentifier }
  const payload = toBackendCreatePayload(part, {
    manufacturerId: findId(refs.manufacturers, part.manufacturer),
    supplierId: findId(refs.suppliers, part.supplier)
  })
  const created = await backendFetch<BackendInventoryItem>(event, 'inventory', { method: 'POST', body: payload })
  return toInventoryPart(created)
}
