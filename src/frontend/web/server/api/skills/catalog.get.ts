import { defineEventHandler } from 'h3'
import { componentsAndDelegationsStoreFor } from '../../utils/componentsAndDelegationsStore'
import { organizationKeyFor } from '../../utils/organizationPartitions'

export default defineEventHandler(async (event) => {
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = componentsAndDelegationsStoreFor(await organizationKeyFor(event))
  return store.getSkillsCatalog()
})
