/**
 * The role catalogue lives in `shared/roles.ts` (one definition for the UI, the Nitro BFF and the
 * Better-Auth configuration; it mirrors the backend's `SecurityConstants.cs` and `Program.cs`).
 * This module re-exports it under the names the app has always imported from `~/utils/roles`, so
 * the UI offers exactly what the BFF and the backend enforce.
 *
 * The names are listed one by one (not `export *`) because Nuxt auto-imports the exports of
 * `app/utils`, and its scanner reads named exports.
 */
export {
  HEIMDALL_ROLES,
  DEFAULT_ROLE,
  POLICY_ROLES,
  USER_ADMIN_ROLES,
  IT_ADMIN_DELEGABLE_ROLES,
  ORGANIZATION_ADMIN_ROLES,
  ORGANIZATIONS_MANAGE_PERMISSION,
  GRANTABLE_PERMISSIONS,
  ROLE_LABELS,
  ROLE_DESCRIPTIONS,
  UI_ROLE_TIERS,
  DEDICATION_TIER_ROLES,
  PEER_GRANTING_ROLES,
  roleInTier,
  dedicationTierOf,
  normalizeRole,
  splitRoles,
  isKnownRole,
  roleSatisfies,
  isPlatformAdminRole,
  hasPlantWideAccess,
  splitPermissions,
  hasPermission,
  isOrganizationAdminRole,
  canManageOrganizations,
  isUserAdminRole,
  roleRank,
  canGrantRole,
  canAdministerUser,
  grantableRoles,
  DIRECTORY_MAPPING_PLATFORM_ONLY_ROLES,
  DIRECTORY_MAPPING_PLATFORM_ONLY_REASON,
  isPlatformOnlyMappingRole,
  mappableDirectoryRoles,
  isDirectoryMappingReadOnly,
  roleLabel,
  roleDescription
} from '../../shared/roles'

export type { HeimdallRole, PolicyName, UiRoleTier, DedicationTier } from '../../shared/roles'
