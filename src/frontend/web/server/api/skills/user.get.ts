import { defineEventHandler, getQuery } from 'h3'
import { skillsStoreFor } from '../../utils/skillsStore'
import { organizationKeyFor } from '../../utils/organizationPartitions'

export default defineEventHandler(async (event) => {
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = skillsStoreFor(await organizationKeyFor(event))
  const query = getQuery(event)
  const userId = query.userId as string | undefined
  return store.getPersonnelSkills(userId)
})
