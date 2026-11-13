import { defineEventHandler } from 'h3'
import { requireUser } from '../../utils/authz'
import { backendAuthHeaders } from '../../utils/backendProxy'
import { fetchAdminRoleDelegation } from '../../utils/adminRoleDelegation'

/**
 * The effective Admin Role Delegation for the UI flags (`useAuthSession`) and the settings page:
 * the backend value with every switch off unless it is exactly `true`, and off whenever the caller
 * cannot read it - the same value the BFF enforces.
 */
export default defineEventHandler(async (event) => {
  await requireUser(event)
  return fetchAdminRoleDelegation(await backendAuthHeaders(event))
})
