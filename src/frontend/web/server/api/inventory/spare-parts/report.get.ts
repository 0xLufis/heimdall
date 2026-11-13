import { defineEventHandler, getQuery } from 'h3'
import { partsInventoryStoreFor } from '../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'

export default defineEventHandler(async (event) => {
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const query = getQuery(event)
  const currency = (query.currency as string) || 'EUR'

  const { reporting } = store.getMachineSpareParts(currency)
  return {
    success: true,
    reporting
  }
})
