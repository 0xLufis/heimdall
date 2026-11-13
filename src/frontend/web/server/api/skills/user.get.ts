import { defineEventHandler, getQuery } from 'h3'
import { componentsAndDelegationsStoreFor } from '../../utils/componentsAndDelegationsStore'
import { organizationKeyFor } from '../../utils/organizationPartitions'

export default defineEventHandler(async (event) => {
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = componentsAndDelegationsStoreFor(await organizationKeyFor(event))
  const query = getQuery(event)
  const userId = query.userId as string | undefined
  return store.getPersonnelSkills(userId)
})
