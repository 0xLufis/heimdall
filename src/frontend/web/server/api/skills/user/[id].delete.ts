import { defineEventHandler, getRouterParam, createError } from 'h3'
import { componentsAndDelegationsStoreFor } from '../../../utils/componentsAndDelegationsStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'
import { requirePolicy } from '../../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SkillsManagement')
  // The caller's organisation's store, never another tenant's (server/utils/organizationPartitions.ts).
  const store = componentsAndDelegationsStoreFor(await organizationKeyFor(event))
  const id = getRouterParam(event, 'id')
  if (!id) {
    throw createError({ statusCode: 400, message: 'Personnel Skill ID is required.' })
  }
  const deleted = store.removeSkillFromUser(id)
  return { success: deleted }
})
