import { randomUUID } from 'node:crypto'
import { and, eq, inArray } from 'drizzle-orm'
import { useDb } from './db'
import * as hbSchema from '../database/drizzle/schema'
import { backendBaseUrl } from './backendBaseUrl'
import { evictBackendSessionCacheForUser } from './sessionSync'
import { HEIMDALL_ROLES, DEFAULT_ROLE, hasPlantWideAccess, normalizeRole, type HeimdallRole } from '../../shared/roles'

/**
 * Directory group -> role for an account that single sign-on creates without an invitation.
 *
 * Where each part comes from:
 *   - the groups: the `groups` claim of the ID token Microsoft Entra ID issued for this sign-in (read
 *     in the provider's `mapProfileToUser`, after Better-Auth obtained the token from the tenant's
 *     token endpoint or verified its signature). Nothing in the request - body, query, header - is read;
 *   - the mapping: the backend's security group mappings (the *Directory group mappings* screen),
 *     evaluated by `POST /api/v1/automation/security-groups/evaluate` with the automation key in
 *     `HEIMDALL_DIRECTORY_MAPPING_API_KEY` (scope `security_groups:evaluate`). The BFF keeps no copy;
 *   - when: once, while the account is created (`gateAccountCreation`, the `directory` route only).
 *     Later sign-ins change nothing, so an administrator's role change is never undone and no existing
 *     account is promoted or demoted by a mapping edit.
 *
 * Without the key, without a `groups` claim, with a backend that does not answer, or with no enabled
 * mapping for any of the groups, the account is created as `user` with no organisation, as before.
 */

/** Environment variable holding the automation API key the BFF evaluates directory groups with. */
export const DIRECTORY_MAPPING_KEY_ENV = 'HEIMDALL_DIRECTORY_MAPPING_API_KEY'

/** Entra ID puts at most 200 groups into a token; anything longer is not a token's claim. */
const MAX_DIRECTORY_GROUPS = 200
const EVALUATE_TIMEOUT_MS = 5_000

export interface DirectoryProvisioning {
  /** The one Heimdall role of the new account; null when no mapping matched (the account is `user`). */
  role: HeimdallRole | null
  /** Organisations the account becomes a `member` of. */
  organizationIds: string[]
  /** Display names of the mappings that matched, for the audit event. */
  matchedGroups: string[]
}

/**
 * The directory groups a provider-issued Entra ID token names for its user: the `groups` claim, and
 * only when the token is of the configured tenant. A token over the group limit carries no `groups`
 * claim (`_claim_names` instead); it yields no groups, and the account starts as `user`.
 */
export function directoryGroupsFromProfile(profile: unknown, tenantId: string | null | undefined): string[] {
  if (!profile || typeof profile !== 'object') return []
  const claims = profile as Record<string, unknown>
  const tenant = typeof tenantId === 'string' ? tenantId.trim().toLowerCase() : ''
  if (!tenant || typeof claims.tid !== 'string' || claims.tid.trim().toLowerCase() !== tenant) return []
  if (!Array.isArray(claims.groups)) return []
  const groups = claims.groups
    .filter((g): g is string => typeof g === 'string')
    .map(g => g.trim())
    .filter(g => g.length > 0 && g.length <= 255)
  return [...new Set(groups)].slice(0, MAX_DIRECTORY_GROUPS)
}

/** Groups of the token behind the current Better-Auth request, keyed by its endpoint context. */
const verifiedGroups = new WeakMap<object, string[]>()

/** Called by the provider's `mapProfileToUser` with the endpoint context of the sign-in. */
export function rememberDirectoryGroups(ctx: object | null | undefined, groups: string[]): void {
  if (ctx && groups.length) verifiedGroups.set(ctx, groups)
}

/** The groups remembered for this request; empty when the provider named none. */
export function verifiedDirectoryGroups(ctx: object | null | undefined): string[] {
  return (ctx && verifiedGroups.get(ctx)) || []
}

interface EvaluatedMapping {
  groupIdentifier?: unknown
  displayName?: unknown
  mappedRole?: unknown
  organizationId?: unknown
  isEnabled?: unknown
}

/**
 * The role and organisations a set of matched mappings gives a new account.
 *
 * One role per account (`auth.user.role` is global: it holds in every organisation the person later works in), so a
 * mapping's role is applied only where no organisation decides it for another (review r9 C-1):
 *   - a platform-wide role (platform administration, plant director) is granted when a mapping names it: the backend
 *     lets only a platform administrator store such a mapping (`SecurityGroupMappingRules.Validate`), so it is that
 *     administrator's explicit decision for that group;
 *   - any other role from a mapping without an organisation (only platform administrators store those);
 *   - any other role from organisation mappings only when all of the matched organisation mappings belong to one
 *     organisation: when the token's groups are mapped by several organisations, none of them chooses the role the
 *     account carries into the others, and the account starts as `user` (an administrator can raise it).
 * Of the roles left, the first in the role catalogue (`shared/roles.ts`, most privileged first). The account joins
 * every organisation a matched mapping names (each organisation admits the people of the groups it mapped), except
 * for a platform-wide role's mapping (not tenant-scoped), the same as the backend's automation sync. Unknown roles
 * and `user` add nothing.
 */
export function directoryProvisioningFrom(mappings: readonly EvaluatedMapping[], groups: readonly string[]): DirectoryProvisioning {
  const presented = new Set(groups.map(g => g.toLowerCase()))
  // Only mappings of a group the token names: the backend's answer is not taken on trust for that.
  const matched = mappings.filter(m => m.isEnabled !== false && typeof m.groupIdentifier === 'string'
    && presented.has(m.groupIdentifier.trim().toLowerCase()))
  const organizationOf = (m: EvaluatedMapping) => (typeof m.organizationId === 'string' ? m.organizationId.trim() : '')
  const tenantOrganizations = new Set(matched
    .filter(m => organizationOf(m) && !hasPlantWideAccess(m.mappedRole))
    .map(organizationOf))
  const roleSources = matched.filter(m => hasPlantWideAccess(m.mappedRole) || !organizationOf(m) || tenantOrganizations.size === 1)
  const roles = new Set(roleSources.map(m => normalizeRole(m.mappedRole)))
  const role = HEIMDALL_ROLES.find(r => r !== DEFAULT_ROLE && roles.has(r)) ?? null
  const organizationIds = [...new Set(matched
    .filter(m => !hasPlantWideAccess(m.mappedRole))
    .map(organizationOf)
    .filter(Boolean))]
  return {
    role,
    organizationIds,
    matchedGroups: matched.map(m => String(m.displayName || m.groupIdentifier))
  }
}

let warnedMissingKey = false

/**
 * Evaluates the groups against the backend's mappings. Null when there is nothing to apply: no
 * groups, no key configured, or the backend refused / did not answer (logged; the sign-in goes on and
 * the account is created as `user`).
 */
export async function resolveDirectoryProvisioning(groups: readonly string[]): Promise<DirectoryProvisioning | null> {
  if (!groups.length) return null
  const key = process.env[DIRECTORY_MAPPING_KEY_ENV]?.trim()
  if (!key) {
    if (!warnedMissingKey) {
      warnedMissingKey = true
      console.warn(`[DirectoryRoleMapping] ${DIRECTORY_MAPPING_KEY_ENV} is not set: directory accounts are created as '${DEFAULT_ROLE}' and the directory group mappings are not applied at sign-in.`)
    }
    return null
  }
  try {
    const response = await fetch(`${backendBaseUrl()}/api/v1/automation/security-groups/evaluate`, {
      method: 'POST',
      headers: { 'content-type': 'application/json', 'X-Api-Key': key },
      body: JSON.stringify({ groupIdentifiers: groups }),
      redirect: 'manual',
      signal: AbortSignal.timeout(EVALUATE_TIMEOUT_MS)
    })
    if (!response.ok) {
      console.warn(`[DirectoryRoleMapping] The backend answered ${response.status} to the group evaluation; the account is created as '${DEFAULT_ROLE}'.`)
      return null
    }
    const body = await response.json() as { matchedMappings?: unknown }
    const provisioning = directoryProvisioningFrom(Array.isArray(body?.matchedMappings) ? body.matchedMappings as EvaluatedMapping[] : [], groups)
    return provisioning.role || provisioning.organizationIds.length ? provisioning : null
  } catch (e) {
    console.warn(`[DirectoryRoleMapping] The group evaluation failed; the account is created as '${DEFAULT_ROLE}':`, (e as Error)?.message || e)
    return null
  }
}

/** Provisioning decided for the account this request creates, keyed by the endpoint context. */
const pendingProvisioning = new WeakMap<object, DirectoryProvisioning>()

export function rememberDirectoryProvisioning(ctx: object | null | undefined, provisioning: DirectoryProvisioning): void {
  if (ctx) pendingProvisioning.set(ctx, provisioning)
}

/** What the directory mapping gave the account created in this request; null when nothing. */
export function directoryProvisioningOf(ctx: object | null | undefined): DirectoryProvisioning | null {
  return (ctx && pendingProvisioning.get(ctx)) || null
}

/**
 * Adds the `member` rows of the mapped organisations (existing organisations only; never owner or
 * admin, never a new organisation). Runs before the first session picks its organisation and again
 * after the user row is committed; rows that exist are left alone.
 */
export async function applyDirectoryMemberships(userId: string | null | undefined, ctx: object | null | undefined): Promise<void> {
  const provisioning = directoryProvisioningOf(ctx)
  if (!userId || !provisioning?.organizationIds.length) return
  const db = useDb()
  const organizations = await db.select({ id: hbSchema.organization.id }).from(hbSchema.organization)
    .where(inArray(hbSchema.organization.id, provisioning.organizationIds))
  let added = false
  for (const { id: organizationId } of organizations) {
    const existing = await db.select({ id: hbSchema.member.id }).from(hbSchema.member)
      .where(and(eq(hbSchema.member.userId, userId), eq(hbSchema.member.organizationId, organizationId))).limit(1)
    if (existing[0]) continue
    await db.insert(hbSchema.member).values({ id: randomUUID(), organizationId, userId, role: 'member', createdAt: new Date() })
    added = true
  }
  if (added) await evictBackendSessionCacheForUser(userId)
}
