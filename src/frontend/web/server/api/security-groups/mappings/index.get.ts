import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'

// Directory-group -> role mappings are IT administration data, stored in the backend
// (SecurityGroupMappingController, same policy). Read as the caller.
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ItAdministration')
  return backendFetch<unknown[]>(event, 'SecurityGroupMapping')
})
