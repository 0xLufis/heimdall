import { backendBaseUrl } from './backendProxy'
import { DEFAULT_ADMIN_ROLE_DELEGATION, normalizeAdminRoleDelegation, type AdminRoleDelegation } from '../../app/utils/adminRoleDelegation'

/** A slow backend must not stall a sign-in or an admin action. */
const DELEGATION_FETCH_TIMEOUT_MS = 2000

/**
 * Reads the Admin Role Delegation setting from the backend as the given caller (session bearer and
 * active organisation, e.g. from `backendAuthHeaders`). Fails closed: without credentials, on a
 * backend error or a refusal (the endpoint requires SystemAdministration) both switches are off.
 */
export async function fetchAdminRoleDelegation(headers: Record<string, string>): Promise<AdminRoleDelegation> {
  // Never call anonymously: in Development the backend runs unauthenticated calls as an admin.
  if (!headers.Authorization) return { ...DEFAULT_ADMIN_ROLE_DELEGATION }
  try {
    const response = await fetch(`${backendBaseUrl()}/api/v1/systemsettings/admin-role-delegation`, {
      headers: { ...headers, Accept: 'application/json' },
      signal: AbortSignal.timeout(DELEGATION_FETCH_TIMEOUT_MS)
    })
    if (!response.ok) return { ...DEFAULT_ADMIN_ROLE_DELEGATION }
    return normalizeAdminRoleDelegation(await response.json())
  } catch {
    return { ...DEFAULT_ADMIN_ROLE_DELEGATION }
  }
}
