/**
 * Heimdall application roles and the role set behind each backend authorization policy.
 *
 * This is the TypeScript definition used by the Nitro BFF (route guards) and the Better-Auth
 * configuration; it lives in `shared/` so the server and the app can both import it.
 * `app/utils/roles.ts` re-exports this file for the UI (role pickers, capability flags), so the
 * controls the UI offers follow the same sets the BFF and the backend enforce.
 * It mirrors:
 *   - `HeimdallRoles`      in src/shared/Heimdall.Contracts/Security/SecurityConstants.cs
 *   - `options.AddPolicy`  in src/backend/Heimdall.Backend.Api/Program.cs
 * `tests/frontend/unit/RoleCatalogConsistency.test.ts` parses both C# files and fails when this
 * file drifts from them, so a role or policy must be changed in both places together.
 */

/** Every role a user can hold, in the order the backend declares them (most privileged first). */
export const HEIMDALL_ROLES = [
  'system_admin',
  'heimdall_admin',
  'admin',
  'plant_director',
  'it_admin',
  'it_site_admin',
  'engineering_admin',
  'plant_engineering_manager',
  'senior_engineering_manager',
  'group_leader',
  'shift_leader',
  'lead_engineer',
  'controls_engineer',
  'engineer',
  'technician',
  'operative_planner',
  'operator',
  'manager',
  'user'
] as const

export type HeimdallRole = typeof HEIMDALL_ROLES[number]

/** Role given to accounts that have none (matches the backend's and Better-Auth's default). */
export const DEFAULT_ROLE: HeimdallRole = 'user'

/** Roles accepted by each backend authorization policy (Program.cs). */
export const POLICY_ROLES = {
  /** System administration: users / roles / sessions, auth and delegation settings, PKI, system settings, API keys. */
  SystemAdministration: ['system_admin', 'heimdall_admin', 'admin'],
  /**
   * Plant data of every organisation, read and write, not tenant-scoped: platform administrators and
   * the plant director (owner decision 2026-11-16: master read/write without system administration).
   */
  PlantWideAccess: ['system_admin', 'heimdall_admin', 'admin', 'plant_director'],
  ItAdministration: ['system_admin', 'it_admin', 'it_site_admin'],
  EngineeringAdministration: ['system_admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager'],
  EndpointConfigManagement: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'group_leader', 'lead_engineer', 'engineer', 'controls_engineer'],
  /** Agent plugins (register / countersign, push, delete): EndpointConfigManagement without the plant director. */
  PluginManagement: ['system_admin', 'heimdall_admin', 'admin', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'group_leader', 'lead_engineer', 'engineer', 'controls_engineer'],
  RemoteExecution: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'group_leader', 'lead_engineer', 'engineer'],
  MaintenanceOperations: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'group_leader', 'shift_leader', 'lead_engineer', 'controls_engineer', 'engineer', 'technician', 'operative_planner', 'operator', 'manager', 'user'],
  LineStopRequest: ['system_admin', 'plant_director', 'plant_engineering_manager', 'operative_planner', 'group_leader'],
  FunctionalSettingsManagement: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager'],
  DelegationManagement: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager', 'group_leader', 'lead_engineer'],
  SkillsManagement: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager', 'group_leader'],
  ComponentManagement: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager', 'lead_engineer', 'controls_engineer', 'engineer', 'technician'],
  EscalationMatrixManagement: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'manager'],
  /**
   * Roles that hold the organization-management right by role: Heimdall administrators plus middle
   * managers and up. The policy is also met by anyone holding the explicit per-user
   * {@link ORGANIZATIONS_MANAGE_PERMISSION} grant - use {@link canManageOrganizations}, not
   * `roleSatisfies`, to decide.
   */
  OrganizationManagement: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'group_leader', 'manager']
} as const satisfies Record<string, readonly HeimdallRole[]>

export type PolicyName = keyof typeof POLICY_ROLES

/**
 * Roles that may administer users through Better-Auth's admin plugin (set role, suspend, revoke
 * sessions). This is enforced by Better-Auth in the BFF, not by a backend policy.
 */
export const USER_ADMIN_ROLES = ['system_admin', 'heimdall_admin', 'admin', 'engineering_admin'] as const satisfies readonly HeimdallRole[]

/**
 * Roles the backend promotes to IT administrators while the "Heimdall admin acts as pseudo IT
 * admin" delegation is switched on (DynamicSecurityGroupClaimsTransformer). Off by default.
 */
export const IT_ADMIN_DELEGABLE_ROLES = ['heimdall_admin', 'admin'] as const satisfies readonly HeimdallRole[]

/**
 * Heimdall administrators and the plant director: they manage every organization. Everyone else who holds the
 * OrganizationManagement policy (by role or by grant) creates organizations and manages only the
 * ones they are a member of. Mirrors `OrganizationManagementRules.HeimdallAdminRoles` in
 * SecurityConstants.cs.
 */
export const ORGANIZATION_ADMIN_ROLES = ['system_admin', 'heimdall_admin', 'admin', 'plant_director'] as const satisfies readonly HeimdallRole[]

/**
 * Explicit per-user permission that grants the OrganizationManagement policy to a user whose role
 * does not (stored in `auth.user.permissions`). Mirrors `HeimdallPermissions.OrganizationsManage`.
 */
export const ORGANIZATIONS_MANAGE_PERMISSION = 'organizations.manage'

/** Explicit per-user permissions that can be granted, with their UI label. */
export const GRANTABLE_PERMISSIONS = {
  [ORGANIZATIONS_MANAGE_PERMISSION]: 'Manage organizations'
} as const

export const ROLE_LABELS: Record<HeimdallRole, string> = {
  system_admin: 'System Administrator',
  heimdall_admin: 'Heimdall Platform Administrator',
  admin: 'Platform Administrator (legacy)',
  plant_director: 'Plant Director',
  it_admin: 'IT Infrastructure Administrator',
  it_site_admin: 'IT Site Administrator',
  engineering_admin: 'Engineering Administrator',
  plant_engineering_manager: 'Plant Engineering Manager',
  senior_engineering_manager: 'Senior Engineering Manager',
  group_leader: 'Engineering Group Leader',
  shift_leader: 'Shift Leader',
  lead_engineer: 'Lead Engineer',
  controls_engineer: 'Controls Engineer',
  engineer: 'Engineer',
  technician: 'Maintenance Technician',
  operative_planner: 'Operative Line Planner',
  operator: 'Operator',
  manager: 'Plant Operations Manager',
  user: 'User'
}

export const ROLE_DESCRIPTIONS: Record<HeimdallRole, string> = {
  system_admin: 'System Administrator: Full platform superuser authority across all modules, IT directory approvals, engineering telemetry, and user management.',
  heimdall_admin: 'Platform Administrator: Master system governance, plant organizations, audit logs, and Identity Studio console access.',
  admin: 'Platform Administrator: Master system governance, plant organizations, audit logs, and Identity Studio console access.',
  plant_director: 'Plant Director: Reads and writes plant data in every organization (machines, groups, tickets, inventory, escalations, scripts), final approvals, and line stop authorization. No system administration.',
  it_admin: 'IT Infrastructure Administrator: Active Directory & Entra ID integration, OU Read/Write approvals, security groups, and PKI.',
  it_site_admin: 'IT Site Administrator: Site-level Active Directory & Entra ID OU approvals, security groups, PKI, and plant networks.',
  engineering_admin: 'Engineering Administrator: Technical functional settings, OT telemetry templates, machine groups, and app user administration.',
  plant_engineering_manager: 'Plant Engineering Manager: Head of site engineering. Functional settings, delegations, skills, endpoint configuration, and line stop approvals.',
  senior_engineering_manager: 'Senior Engineering Manager: Engineering administration, endpoint configuration, and remote commands for the operations they lead.',
  manager: 'Plant Line Management: Manages operational teams, technician shift rotas, and absence authorizations.',
  group_leader: 'Engineering Group Leader: Station, line, and technology dedications across production cells.',
  shift_leader: 'Technician Shift Leader: Shift maintenance scheduling and dedicated shift technicians.',
  lead_engineer: 'Lead Engineer: Endpoint configuration, remote commands, delegations, and component lifecycle for their machine groups.',
  controls_engineer: 'Controls Engineer: PLC automation, TwinCAT Copia code review, telemetry models, and machine diagnosis.',
  engineer: 'Controls Engineer: PLC automation, TwinCAT Copia code review, telemetry models, and machine diagnosis.',
  technician: 'Maintenance Technician: Incident triage, field repair dispatch, telemetry inspection, and parts management.',
  operative_planner: 'Operative Line Planner: Line stop requests, production windows, and shift quotas.',
  operator: 'Operator: Machine line operator. Incident reporting and machine status overview.',
  user: 'User: Signed-in account without a plant role. Incident reporting and machine status overview.'
}

/**
 * UI capability tiers that no single backend policy describes (dashboards, dedication pickers,
 * menus). Exact role names - they replace the substring regexes `useAuthSession` used (`/manager/`,
 * `/engineer/`, ...), which also matched any future role containing the word. Each tier lists the
 * roles that hold it, higher tiers included where the UI treated them as included.
 */
const ADMINISTRATOR_ROLE_LIST = ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'it_admin', 'it_site_admin', 'engineering_admin'] as const
const ENGINEERING_MANAGER_ROLE_LIST = [...ADMINISTRATOR_ROLE_LIST, 'plant_engineering_manager', 'senior_engineering_manager', 'manager', 'operative_planner'] as const
const ENGINEER_ROLE_LIST = [...ENGINEERING_MANAGER_ROLE_LIST, 'lead_engineer', 'controls_engineer', 'engineer'] as const

export const UI_ROLE_TIERS = {
  /** Every administrator role plus the plant director. */
  administrator: ADMINISTRATOR_ROLE_LIST,
  plantEngineeringManager: ['system_admin', 'plant_director', 'plant_engineering_manager'],
  seniorEngineeringManager: ['system_admin', 'plant_director', 'plant_engineering_manager', 'senior_engineering_manager'],
  operativePlanner: ['system_admin', 'plant_director', 'plant_engineering_manager', 'senior_engineering_manager', 'manager', 'operative_planner'],
  /** Administrators, managers and planners. */
  engineeringManager: ENGINEERING_MANAGER_ROLE_LIST,
  groupLeader: [...ENGINEERING_MANAGER_ROLE_LIST, 'group_leader', 'lead_engineer'],
  shiftLeader: [...ENGINEERING_MANAGER_ROLE_LIST, 'group_leader', 'shift_leader'],
  engineer: ENGINEER_ROLE_LIST,
  technician: [...ENGINEER_ROLE_LIST, 'shift_leader', 'technician']
} as const satisfies Record<string, readonly HeimdallRole[]>

export type UiRoleTier = keyof typeof UI_ROLE_TIERS

/** True when any of the given roles holds the UI tier. */
export function roleInTier(role: unknown, tier: UiRoleTier): boolean {
  const members = UI_ROLE_TIERS[tier] as readonly string[]
  return splitRoles(role).some(r => members.includes(r))
}

/** Scope of the dedications a role manages: everyone below a manager, a group, a shift, or itself. */
export type DedicationTier = 'self' | 'shift' | 'group' | 'manager'

/** Roles that manage dedications at each tier (highest first); everyone else manages their own. */
export const DEDICATION_TIER_ROLES: ReadonlyArray<readonly [DedicationTier, readonly HeimdallRole[]]> = [
  ['manager', [...ADMINISTRATOR_ROLE_LIST, 'plant_engineering_manager', 'senior_engineering_manager', 'manager', 'operative_planner']],
  ['group', ['group_leader', 'lead_engineer']],
  ['shift', ['shift_leader']]
]

export function dedicationTierOf(role: unknown): DedicationTier {
  const roles = splitRoles(role)
  for (const [tier, members] of DEDICATION_TIER_ROLES) {
    if (roles.some(r => (members as readonly string[]).includes(r))) return tier
  }
  return 'self'
}

/** Lower-cases and trims a role string; `null`/empty become an empty string. */
export function normalizeRole(role: unknown): string {
  return typeof role === 'string' ? role.trim().toLowerCase() : ''
}

/**
 * Better-Auth can store several roles as a comma-separated string. Heimdall assigns exactly one
 * role per user (the backend issues the stored string as a single role claim), but values are
 * split defensively so a stray "a,b" never matches as a whole.
 */
export function splitRoles(role: unknown): string[] {
  if (Array.isArray(role)) return role.flatMap(splitRoles)
  return normalizeRole(role).split(',').map(r => r.trim()).filter(Boolean)
}

export function isKnownRole(role: unknown): role is HeimdallRole {
  return (HEIMDALL_ROLES as readonly string[]).includes(normalizeRole(role))
}

/** True when any of the given roles is accepted by the backend policy of that name. */
export function roleSatisfies(role: unknown, policy: PolicyName): boolean {
  const allowed = POLICY_ROLES[policy] as readonly string[]
  return splitRoles(role).some(r => allowed.includes(r))
}

/**
 * Platform administrators: system administration (the backend's SystemAdministration policy). The
 * plant director is not one; for "sees every organization" use {@link hasPlantWideAccess}.
 */
export function isPlatformAdminRole(role: unknown): boolean {
  return roleSatisfies(role, 'SystemAdministration')
}

/**
 * Not tenant-scoped: reads and writes plant data of every organization. Same definition as the
 * backend's PlantWideAccess policy (TenantScopeMiddleware, MaintenanceHub).
 */
export function hasPlantWideAccess(role: unknown): boolean {
  return roleSatisfies(role, 'PlantWideAccess')
}

/**
 * Per-user permission keys are stored comma-separated in `auth.user.permissions` (like Better-Auth
 * stores several roles). Accepts that string, an array or nothing; returns trimmed, lower-cased,
 * de-duplicated keys.
 */
export function splitPermissions(value: unknown): string[] {
  const raw = Array.isArray(value) ? value.flatMap(v => String(v ?? '').split(',')) : String(value ?? '').split(',')
  return [...new Set(raw.map(p => p.trim().toLowerCase()).filter(Boolean))]
}

export function hasPermission(permissions: unknown, permission: string): boolean {
  return splitPermissions(permissions).includes(permission.toLowerCase())
}

/** Heimdall administrators manage every organization (not only the ones they are a member of). */
export function isOrganizationAdminRole(role: unknown): boolean {
  return splitRoles(role).some(r => (ORGANIZATION_ADMIN_ROLES as readonly string[]).includes(r))
}

/** The OrganizationManagement policy: by role, or by the explicit `organizations.manage` grant. */
export function canManageOrganizations(role: unknown, permissions?: unknown): boolean {
  return roleSatisfies(role, 'OrganizationManagement') || hasPermission(permissions, ORGANIZATIONS_MANAGE_PERMISSION)
}

export function isUserAdminRole(role: unknown): boolean {
  return splitRoles(role).some(r => (USER_ADMIN_ROLES as readonly string[]).includes(r))
}

/**
 * Privilege tier used to stop user administrators from escalating:
 *   3  system_admin (holds every policy)
 *   2  other platform administrators (SystemAdministration) and the plant director (PlantWideAccess):
 *      the plant director administers nobody (not in USER_ADMIN_ROLES) but keeps this rank so that
 *      only system_admin / heimdall_admin can grant the role or administer its holder
 *   1  IT / engineering administration roles
 *   0  everyone else
 */
export function roleRank(role: unknown): number {
  let rank = 0
  for (const r of splitRoles(role)) {
    if (r === 'system_admin') rank = Math.max(rank, 3)
    else if ((POLICY_ROLES.PlantWideAccess as readonly string[]).includes(r)) rank = Math.max(rank, 2)
    else if (
      (POLICY_ROLES.ItAdministration as readonly string[]).includes(r) ||
      (POLICY_ROLES.EngineeringAdministration as readonly string[]).includes(r)
    ) rank = Math.max(rank, 1)
  }
  return rank
}

/**
 * Roles that may grant roles of their own rank and administer peers of their own rank. Everyone
 * else grants and administers strictly below their rank, so e.g. an engineering administrator
 * (rank 1) can no longer make someone an `it_admin` or `engineering_admin` (also rank 1).
 */
export const PEER_GRANTING_ROLES = ['system_admin', 'heimdall_admin'] as const satisfies readonly HeimdallRole[]

/**
 * The rank a role acts with when it grants roles or administers users. The plant director is ranked 2
 * as a target (see {@link roleRank}) but holds no system administration, so it acts with rank -1: it
 * grants no role and administers no user, whatever path the request takes.
 */
function actingRank(actorRole: unknown): number {
  const roles = splitRoles(actorRole)
  const ranks = roles.map(r => (r !== 'system_admin' && roleRank(r) === 2 && !(POLICY_ROLES.SystemAdministration as readonly string[]).includes(r)) ? -1 : roleRank(r))
  return ranks.length ? Math.max(...ranks) : 0
}

function mayActAtOwnRank(actorRole: unknown): boolean {
  return splitRoles(actorRole).some(r => (PEER_GRANTING_ROLES as readonly string[]).includes(r))
}

/**
 * The rank rule for granting: a role strictly below the granter's rank, or at the granter's rank for
 * {@link PEER_GRANTING_ROLES}. Never above. Applies to every role-change path (Better-Auth admin
 * endpoints, Identity Studio) and drives the UI role pickers.
 */
export function canGrantRole(actorRole: unknown, role: unknown): boolean {
  const actorRank = actingRank(actorRole)
  const grantedRank = roleRank(role)
  return grantedRank < actorRank || (grantedRank === actorRank && mayActAtOwnRank(actorRole))
}

/**
 * The rank rule for administering another user (role change, suspension, sessions, password): the
 * target ranks strictly below the actor, or at the actor's rank for {@link PEER_GRANTING_ROLES}.
 */
export function canAdministerUser(actorRole: unknown, targetRole: unknown): boolean {
  const actorRank = actingRank(actorRole)
  const targetRank = roleRank(targetRole)
  return targetRank < actorRank || (targetRank === actorRank && mayActAtOwnRank(actorRole))
}

/** The roles the actor may grant, in catalogue order (for role pickers). */
export function grantableRoles(actorRole: unknown): HeimdallRole[] {
  return HEIMDALL_ROLES.filter(role => canGrantRole(actorRole, role))
}

/**
 * Roles only a platform administrator (`SystemAdministration`) may map a directory group to: the platform-wide
 * roles and the IT and engineering administration roles. Mirrors the backend's
 * `SecurityGroupMappingRules.PlatformOnlyRoles` exactly (`DirectoryMappingTenantRoles.test.ts` compares them): a
 * tenant IT administrator maps groups only to roles below IT and engineering administration (400) and changes or
 * deletes no mapping that grants one of these (403).
 */
export const DIRECTORY_MAPPING_PLATFORM_ONLY_ROLES = [
  'system_admin',
  'heimdall_admin',
  'admin',
  'plant_director',
  'it_admin',
  'it_site_admin',
  'engineering_admin',
  'plant_engineering_manager',
  'senior_engineering_manager'
] as const satisfies readonly HeimdallRole[]

/** Why a tenant cannot pick, change or remove an administrative directory group mapping (tooltip and notice). */
export const DIRECTORY_MAPPING_PLATFORM_ONLY_REASON =
  'Only platform administrators map a directory group to IT or engineering administration or above, and change or remove such a mapping.'

/** True when `role` is one only a platform administrator may map a directory group to (unknown roles: false). */
export function isPlatformOnlyMappingRole(role: unknown): boolean {
  return (DIRECTORY_MAPPING_PLATFORM_ONLY_ROLES as readonly string[]).includes(normalizeRole(role))
}

/** The roles the actor may map a directory group to, in catalogue order: every role for platform administrators. */
export function mappableDirectoryRoles(actorRole: unknown): HeimdallRole[] {
  return isPlatformAdminRole(actorRole) ? [...HEIMDALL_ROLES] : HEIMDALL_ROLES.filter(role => !isPlatformOnlyMappingRole(role))
}

/** True when the actor may only read `mapping`: a non-platform administrator and a mapping to a platform-only role. */
export function isDirectoryMappingReadOnly(mapping: { mappedRole?: string | null } | null | undefined, actorRole: unknown): boolean {
  return !!mapping && !isPlatformAdminRole(actorRole) && isPlatformOnlyMappingRole(mapping.mappedRole)
}

export function roleLabel(role: unknown): string {
  const r = normalizeRole(role)
  return isKnownRole(r) ? ROLE_LABELS[r] : (r || ROLE_LABELS[DEFAULT_ROLE])
}

export function roleDescription(role: unknown): string {
  const r = normalizeRole(role)
  return isKnownRole(r) ? ROLE_DESCRIPTIONS[r] : ROLE_DESCRIPTIONS[DEFAULT_ROLE]
}
