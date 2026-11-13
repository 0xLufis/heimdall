import { backendBaseUrl } from './backendBaseUrl'
import { normalizeEffectiveAdminRoleDelegation, type EffectiveAdminRoleDelegation } from '../../app/utils/adminRoleDelegation'

/** A slow backend must not stall a sign-in or an admin action. */
const DELEGATION_FETCH_TIMEOUT_MS = 2000

/**
 * Reads the effective Admin Role Delegation from the backend as the given caller (session bearer and
 * active organisation, e.g. from `backendAuthHeaders`): `GET .../admin-role-delegation/effective`,
 * which every signed-in user may read (the stored-setting GET needs SystemAdministration, so an
 * engineering administrator used to read "off" whatever was stored). Fails closed: without
 * credentials, on a backend error or a refusal every switch is off.
 */
export async function fetchAdminRoleDelegation(headers: Record<string, string>): Promise<EffectiveAdminRoleDelegation> {
  // Never call anonymously: in Development the backend runs unauthenticated calls as an admin.
  if (!headers.Authorization) return normalizeEffectiveAdminRoleDelegation(null)
  try {
    const response = await fetch(`${backendBaseUrl()}/api/v1/systemsettings/admin-role-delegation/effective`, {
      headers: { ...headers, Accept: 'application/json' },
      signal: AbortSignal.timeout(DELEGATION_FETCH_TIMEOUT_MS)
    })
    if (!response.ok) return normalizeEffectiveAdminRoleDelegation(null)
    return normalizeEffectiveAdminRoleDelegation(await response.json())
  } catch {
    return normalizeEffectiveAdminRoleDelegation(null)
  }
}
