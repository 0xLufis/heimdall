import { defineEventHandler } from 'h3'
import { partsInventoryStoreFor } from '../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'

export default defineEventHandler(async (event) => {
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const templates = store.getTemplates()
  return {
    success: true,
    totalCount: templates.length,
    templates
  }
})
