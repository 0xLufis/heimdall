import { IT_ADMIN_DELEGABLE_ROLES, isUserAdminRole, ORGANIZATION_ADMIN_ROLES, roleSatisfies, splitRoles } from './roles'

/**
 * The "Admin Role Delegation" system setting (backend `SystemSettings`, key `AdminRoleDelegation`,
 * `GET/PUT /api/v1/systemsettings/admin-role-delegation`, read by everyone through `.../effective`). One definition for the UI flags
 * (`useAuthSession`), the settings page and the BFF enforcement (`server/utils/adminRoleDelegation.ts`).
 *
 * Both switches are off unless the stored value is exactly `true`: the backend's claims
 * transformer applies the pseudo-IT-admin delegation only then, and the UI used to default to
 * "on", so it showed rights the backend refused.
 */
export interface AdminRoleDelegation {
  /** `heimdall_admin` / `admin` act as IT administrators (backend: DynamicSecurityGroupClaimsTransformer). */
  heimdallAdminIsPseudoItAdmin: boolean
  /** `engineering_admin` may create and administer accounts in the main app (BFF: adminGuard). */
  allowEngineeringAdminUserCreation: boolean
}

/**
 * `GET /api/v1/systemsettings/admin-role-delegation/effective` (any signed-in user): the two switches
 * plus whether each applies to the caller's own roles, as the backend's claims transformer sees them.
 */
export interface EffectiveAdminRoleDelegation extends AdminRoleDelegation {
  pseudoItAdminAppliesToCaller: boolean
  userCreationAppliesToCaller: boolean
}

export const DEFAULT_ADMIN_ROLE_DELEGATION: Readonly<AdminRoleDelegation> = Object.freeze({
  heimdallAdminIsPseudoItAdmin: false,
  allowEngineeringAdminUserCreation: false
})

/** Any stored / received value to a delegation; everything but a literal `true` is off. */
export function normalizeAdminRoleDelegation(raw: unknown): AdminRoleDelegation {
  const value = raw && typeof raw === 'object' ? raw as Record<string, unknown> : {}
  return {
    heimdallAdminIsPseudoItAdmin: value.heimdallAdminIsPseudoItAdmin === true,
    allowEngineeringAdminUserCreation: value.allowEngineeringAdminUserCreation === true
  }
}

/** The effective read; everything but a literal `true` is off (also the fail-closed value). */
export function normalizeEffectiveAdminRoleDelegation(raw: unknown): EffectiveAdminRoleDelegation {
  const value = raw && typeof raw === 'object' ? raw as Record<string, unknown> : {}
  return {
    ...normalizeAdminRoleDelegation(value),
    pseudoItAdminAppliesToCaller: value.pseudoItAdminAppliesToCaller === true,
    userCreationAppliesToCaller: value.userCreationAppliesToCaller === true
  }
}

/** IT administration by role, or by the pseudo-IT-admin delegation for Heimdall administrators. */
export function actsAsItAdmin(role: unknown, delegation: AdminRoleDelegation): boolean {
  if (roleSatisfies(role, 'ItAdministration')) return true
  return delegation.heimdallAdminIsPseudoItAdmin && splitRoles(role).some(r => (IT_ADMIN_DELEGABLE_ROLES as readonly string[]).includes(r))
}

/**
 * May the role create and administer user accounts in the main app (Better-Auth admin plugin)?
 * Platform administrators always; other user-administrator roles (`engineering_admin`) only while
 * `allowEngineeringAdminUserCreation` is on.
 */
export function mayAdministerUsers(role: unknown, delegation: AdminRoleDelegation): boolean {
  if (!isUserAdminRole(role)) return false
  if (splitRoles(role).some(r => (ORGANIZATION_ADMIN_ROLES as readonly string[]).includes(r))) return true
  return delegation.allowEngineeringAdminUserCreation
}

/** True when the role's user administration depends on the delegation setting at all. */
export function userAdministrationNeedsDelegation(role: unknown): boolean {
  return isUserAdminRole(role) && !splitRoles(role).some(r => (ORGANIZATION_ADMIN_ROLES as readonly string[]).includes(r))
}
