import { defineEventHandler, getQuery } from 'h3'
import { loadRegistryPage, parseRegistryQuery } from '../../utils/inventoryRegistryBackend'

/**
 * One page of the parts registry: `GET /api/inventory/registry?limit=&cursor=&sort=&dir=&q=&category=
 * &trackingType=&stockAlert=&condition=&operationalState=&currency=` -> `{ items, nextCursor, total,
 * rollups, kpis, pagedBy }` (see `utils/inventoryRegistryBackend.ts`).
 */
export default defineEventHandler(async (event) => {
  const query = getQuery(event)
  const currency = typeof query.currency === 'string' && query.currency ? query.currency : 'EUR'
  return loadRegistryPage(event, parseRegistryQuery(query), currency)
})
