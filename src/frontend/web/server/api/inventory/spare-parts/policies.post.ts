import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { partsInventoryStoreFor } from '../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'
import { catalogueKey, createSparePartPolicy, getSparePartPolicy, putSparePartPolicy, withCoverage } from '../../../utils/partsCatalogueBackend'

const NUMERIC = ['fractionalRatio', 'minQuantity', 'minQuantityScalar', 'upperBoundQuantity', 'upperBoundCostEur', 'activeMachinesInProduction', 'unitPriceEur', 'unitsPerMachine'] as const

/**
 * Updates a spare-part policy (`{ id, ...fields }`: read from the backend, merged, PUT back) or,
 * without an `id`, creates one (`machineId`, `partId` required). ComponentManagement.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const body = await readBody(event).catch(() => null)
  if (!body || typeof body !== 'object') throw createError({ statusCode: 400, statusMessage: 'Policy payload is required.' })
  const updates: Record<string, unknown> = { ...body }
  for (const key of NUMERIC) {
    if (updates[key] === undefined || updates[key] === null || updates[key] === '') continue
    const n = Number(updates[key])
    if (!Number.isFinite(n)) throw createError({ statusCode: 400, statusMessage: `${key} must be a number.` })
    updates[key] = n
  }

  const saved = body.id
    ? await (async () => {
        const id = catalogueKey(body.id)
        const current = await getSparePartPolicy(event, id)
        return putSparePartPolicy(event, id, { ...current, ...updates, id } as any)
      })()
    : await createSparePartPolicy(event, updates as any)

  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  return { success: true, sparePart: withCoverage(saved, id => store.sparesOnHand(id)) }
})
