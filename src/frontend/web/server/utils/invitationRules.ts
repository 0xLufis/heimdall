import { createHash, randomBytes } from 'node:crypto'
import { DEFAULT_ROLE, canGrantRole, canManageOrganizations, hasPlantWideAccess, isKnownRole, isPlatformAdminRole, isUserAdminRole, normalizeRole, splitRoles } from '../../shared/roles'
import { mayAdministerUsers, type AdminRoleDelegation } from '../../app/utils/adminRoleDelegation'
import { evaluateOrganizationAction, type OrganizationActor } from './organizationRules'

/**
 * Accounts are created by invitation only (owner decision 2026-11-16). The rules, without any
 * database access (the database side is ./invitationStore.ts, the Better-Auth hooks call both):
 *
 *   - Who may invite: holders of the OrganizationManagement right for an organization they manage
 *     (the `manageMembers` rule of ./organizationRules.ts), except the plant director, who holds no
 *     auth management and so creates no accounts.
 *   - What an invitation names: one organization, a member role in it (owner / admin / member, same
 *     limits as adding a member) and the Heimdall role of the new account. That role is `user`
 *     unless the inviter is a user administrator who could assign it through the admin endpoints
 *     (`canGrantRole`, and for engineering administrators the Admin Role Delegation switch): an
 *     invitation never grants more than the inviter could grant an existing account.
 *   - Redeeming: the one-time link token must match a pending, unexpired invitation addressed to
 *     the e-mail address that signs up. Accepting consumes it.
 *   - Every path that creates an account is classified by {@link classifyAccountCreation}; what is
 *     not listed there is refused.
 *
 * Only the SHA-256 of a link token is stored. The inviter sees the link once (the app sends no
 * mail); "new link" replaces the token, which also ends the old link.
 */

/** How long an invitation link works. */
export const INVITATION_TTL_MS = 7 * 24 * 60 * 60 * 1000

/** Better-Auth organization-plugin status values. */
export type InvitationStatus = 'pending' | 'accepted' | 'rejected' | 'canceled'

export interface InvitationRecord {
  id: string
  organizationId: string
  email: string
  /** Member role inside the organization. */
  role: string | null
  /** Heimdall role of the account to create. */
  userRole?: string | null
  status: string
  expiresAt: Date | string
  tokenHash?: string | null
}

/** A new one-time link token (256 random bits, URL-safe). */
export function generateInvitationToken(): string {
  return randomBytes(32).toString('base64url')
}

/** What is stored and looked up instead of the token. */
export function hashInvitationToken(token: string): string {
  return createHash('sha256').update(token, 'utf8').digest('hex')
}

/** Link tokens are 43 base64url characters; anything else is not looked up. */
export function isInvitationTokenShaped(token: unknown): token is string {
  return typeof token === 'string' && /^[A-Za-z0-9_-]{43}$/.test(token)
}

export function normalizeInvitationEmail(email: unknown): string {
  return typeof email === 'string' ? email.trim().toLowerCase() : ''
}

/** The plant director reads and writes plant data everywhere but holds no auth management. */
function holdsNoAuthManagement(role: unknown): boolean {
  return hasPlantWideAccess(role) && !isPlatformAdminRole(role)
}

/** True when the role (or grant) lets the user invite at all; the organization decides the rest. */
export function mayInviteUsers(role: unknown, permissions?: unknown): boolean {
  return canManageOrganizations(role, permissions) && !holdsNoAuthManagement(role)
}

export interface InvitationCreateContext {
  /** The inviter's member role in the target organization; null when not a member. */
  actorMemberRole?: string | null
  /** Member role the invitation grants in the organization. */
  memberRole: string
  /** Heimdall role the new account gets. */
  userRole: string
  /** Admin Role Delegation setting; only read when the inviter is a user administrator below the platform administrators. */
  delegation?: AdminRoleDelegation | null
}

/** Returns the reason the invitation must be refused, or `null` when it may be created, listed, revoked or re-issued. */
export function evaluateInvitationAction(actor: OrganizationActor, context: InvitationCreateContext): string | null {
  if (!mayInviteUsers(actor.role, actor.permissions)) {
    return holdsNoAuthManagement(actor.role)
      ? 'The plant director does not manage accounts: invitations are issued by organisation managers and platform administrators.'
      : 'Inviting requires the OrganizationManagement right (Heimdall administrators, middle managers and up, or an explicit grant).'
  }
  const organizationRefusal = evaluateOrganizationAction(actor, 'manageMembers', { actorMemberRole: context.actorMemberRole, grantedRole: context.memberRole })
  if (organizationRefusal) return organizationRefusal

  const requested = splitRoles(context.userRole)
  if (requested.length !== 1 || !isKnownRole(requested[0])) return 'An invitation names exactly one known Heimdall role.'
  if (requested[0] === DEFAULT_ROLE) return null

  // Any other role is a role assignment: the same rule as /api/auth/admin/set-role (adminGuard.ts).
  const delegation = context.delegation ?? { heimdallAdminIsPseudoItAdmin: false, allowEngineeringAdminUserCreation: false }
  if (!isUserAdminRole(actor.role) || !mayAdministerUsers(actor.role, delegation)) {
    return `Only user administrators invite with a role other than '${DEFAULT_ROLE}': the account starts as '${DEFAULT_ROLE}' and an administrator assigns its role.`
  }
  if (!canGrantRole(actor.role, requested[0])) {
    return `Your role may not grant the '${requested[0]}' role: only roles below your own privilege level.`
  }
  return null
}

export type InvitationUseRefusal = 'missing' | 'unknown' | 'used' | 'revoked' | 'expired' | 'wrong-email'

export const INVITATION_USE_MESSAGES: Record<InvitationUseRefusal, string> = {
  missing: 'Accounts are created by invitation only. Ask an organisation manager for an invitation link.',
  unknown: 'This invitation link is not valid. Ask for a new one.',
  used: 'This invitation has already been used. Sign in with the account it created.',
  revoked: 'This invitation was withdrawn. Ask for a new one.',
  expired: 'This invitation has expired. Ask for a new link.',
  'wrong-email': 'This invitation was issued for a different e-mail address.'
}

/**
 * Whether the invitation may create an account for `email` now: the refusal, or `null`. `invitation`
 * is what the token (or, for an invited single sign-on account, the address) resolved to.
 */
export function evaluateInvitationUse(
  invitation: InvitationRecord | null | undefined,
  use: { email?: unknown; now?: Date; tokenPresented?: boolean }
): InvitationUseRefusal | null {
  if (!invitation) return use.tokenPresented === false ? 'missing' : 'unknown'
  if (invitation.status === 'accepted') return 'used'
  if (invitation.status !== 'pending') return 'revoked'
  const expires = invitation.expiresAt instanceof Date ? invitation.expiresAt.getTime() : Date.parse(String(invitation.expiresAt))
  if (!Number.isFinite(expires) || expires <= (use.now ?? new Date()).getTime()) return 'expired'
  if (use.email !== undefined && normalizeInvitationEmail(use.email) !== normalizeInvitationEmail(invitation.email)) return 'wrong-email'
  return null
}

/** The Heimdall role an accepted invitation creates the account with (never more than it names). */
export function invitationUserRole(invitation: Pick<InvitationRecord, 'userRole'>): string {
  const role = normalizeRole(invitation.userRole)
  return isKnownRole(role) ? role : DEFAULT_ROLE
}

/**
 * How an account-creating request is treated:
 *   - `invitation-token`: needs the link token of an invitation for that e-mail address;
 *   - `invitation-email`: single sign-on with a provider anyone can hold an account at: needs a
 *     pending invitation for the address the provider verified;
 *   - `directory`: single sign-on against the organisation's own directory tenant, which is the gate;
 *   - `administrator`: created by a signed-in user administrator (guarded by adminGuard.ts);
 *   - `development`: server-side seeding in a development build with dev features on;
 *   - `refused`: everything else.
 */
export type AccountCreationRoute = 'invitation-token' | 'invitation-email' | 'directory' | 'administrator' | 'development' | 'refused'

export interface AccountCreationRequest {
  /** Better-Auth endpoint path (`/sign-up/email`, `/callback/:id`, ...); empty outside an endpoint. */
  path?: string | null
  /** True when the endpoint was reached over HTTP; false for a server-side `auth.api` call. */
  viaHttp: boolean
  /** Development build with dev features on (`isExplicitDevMode()`): constant false in production builds. */
  devMode: boolean
  /** Social provider of a single sign-on request. */
  providerId?: string | null
  /** Providers bound to the organisation's own directory tenant. */
  directoryProviders?: readonly string[]
}

const SOCIAL_SIGN_IN_PATHS = ['/callback/:id', '/sign-in/social', '/oauth2/callback/:providerId']

export function classifyAccountCreation(request: AccountCreationRequest): AccountCreationRoute {
  const path = request.path || ''
  if (path === '/admin/create-user') return 'administrator'
  if (path === '/sign-up/email') {
    if (request.viaHttp) return 'invitation-token'
    return request.devMode ? 'development' : 'refused'
  }
  if (SOCIAL_SIGN_IN_PATHS.includes(path)) {
    return request.providerId && (request.directoryProviders ?? []).includes(request.providerId) ? 'directory' : 'invitation-email'
  }
  // No endpoint at all: a server-side adapter call (dev seeding). Never reachable over HTTP.
  if (!path && !request.viaHttp) return request.devMode ? 'development' : 'refused'
  return 'refused'
}

/**
 * Microsoft tenant values that accept accounts of any organisation (or personal accounts): with one
 * of them the directory is not the organisation's gate and an invitation is required.
 */
const MULTI_TENANT_IDS = ['common', 'organizations', 'consumers']

/** True when the Microsoft sign-in is bound to one directory tenant. */
export function isSingleTenantDirectory(tenantId: unknown): boolean {
  const tenant = typeof tenantId === 'string' ? tenantId.trim().toLowerCase() : ''
  return tenant !== '' && !MULTI_TENANT_IDS.includes(tenant)
}
