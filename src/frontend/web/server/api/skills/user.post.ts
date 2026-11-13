import { defineEventHandler, readBody, createError } from 'h3'
import { componentsAndDelegationsStoreFor } from '../../utils/componentsAndDelegationsStore'
import { organizationKeyFor } from '../../utils/organizationPartitions'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SkillsManagement')
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = componentsAndDelegationsStoreFor(await organizationKeyFor(event))
  const body = await readBody(event)
  if (!body.userId || !body.skillId) {
    throw createError({ statusCode: 400, message: 'userId and skillId are required.' })
  }
  return store.assignSkillToUser(body)
})
