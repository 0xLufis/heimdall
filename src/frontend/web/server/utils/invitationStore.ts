import { randomUUID } from 'node:crypto'
import { and, desc, eq, sql } from 'drizzle-orm'
import { APIError } from 'better-auth/api'
import { useDb } from './db'
import * as hbSchema from '../database/drizzle/schema'
import { isExplicitDevMode } from './devMode'
import { evictBackendSessionCacheForUser } from './sessionSync'
import { DEFAULT_ROLE } from '../../shared/roles'
import { rememberDirectoryProvisioning, resolveDirectoryProvisioning, verifiedDirectoryGroups } from './directoryRoleMapping'
import {
  INVITATION_TTL_MS, INVITATION_USE_MESSAGES, classifyAccountCreation, evaluateInvitationUse, generateInvitationToken,
  hashInvitationToken, invitationUserRole, isInvitationTokenShaped, isSingleTenantDirectory, normalizeInvitationEmail,
  type InvitationRecord
} from './invitationRules'

/**
 * Database side of sign-up by invitation (rules: ./invitationRules.ts): the invitation rows of the
 * `auth` schema, and the two Better-Auth database hooks that make them the only way to an account
 * ({@link gateAccountCreation} before a user row is written, {@link redeemInvitationFor} once it is).
 */

type InvitationRow = typeof hbSchema.invitation.$inferSelect

export async function findInvitationByToken(token: unknown): Promise<InvitationRow | null> {
  if (!isInvitationTokenShaped(token)) return null
  const rows = await useDb().select().from(hbSchema.invitation).where(eq(hbSchema.invitation.tokenHash, hashInvitationToken(token))).limit(1)
  return rows[0] ?? null
}

/** The newest pending sign-up invitation for the address (single sign-on carries no link token). */
export async function findPendingInvitationByEmail(email: string): Promise<InvitationRow | null> {
  const rows = await useDb().select().from(hbSchema.invitation)
    .where(and(
      sql`lower(${hbSchema.invitation.email}) = ${normalizeInvitationEmail(email)}`,
      eq(hbSchema.invitation.status, 'pending'),
      sql`${hbSchema.invitation.tokenHash} is not null`
    ))
    .orderBy(desc(hbSchema.invitation.createdAt))
  const now = new Date()
  return rows.find(row => evaluateInvitationUse(row, { now }) === null) ?? rows[0] ?? null
}

export interface NewInvitation {
  organizationId: string
  email: string
  memberRole: string
  userRole: string
  inviterId: string
}

/**
 * Creates the invitation and returns it with the link token (the only time the token exists in
 * clear). A pending invitation of the same address into the same organization is withdrawn, so one
 * address holds one working link per organization.
 */
export async function createInvitation(input: NewInvitation, now = new Date()): Promise<{ invitation: InvitationRow; token: string }> {
  const db = useDb()
  const email = normalizeInvitationEmail(input.email)
  await db.update(hbSchema.invitation).set({ status: 'canceled' })
    .where(and(
      eq(hbSchema.invitation.organizationId, input.organizationId),
      sql`lower(${hbSchema.invitation.email}) = ${email}`,
      eq(hbSchema.invitation.status, 'pending')
    ))
  const token = generateInvitationToken()
  const invitation: InvitationRow = {
    id: randomUUID(),
    organizationId: input.organizationId,
    email,
    role: input.memberRole,
    status: 'pending',
    expiresAt: new Date(now.getTime() + INVITATION_TTL_MS),
    createdAt: now,
    inviterId: input.inviterId,
    tokenHash: hashInvitationToken(token),
    userRole: input.userRole
  }
  await db.insert(hbSchema.invitation).values(invitation)
  return { invitation, token }
}

/** Replaces the link token of a pending invitation and restarts its lifetime; the old link stops working. */
export async function reissueInvitation(invitationId: string, now = new Date()): Promise<{ invitation: InvitationRow; token: string } | null> {
  const token = generateInvitationToken()
  const rows = await useDb().update(hbSchema.invitation)
    .set({ tokenHash: hashInvitationToken(token), expiresAt: new Date(now.getTime() + INVITATION_TTL_MS) })
    .where(and(eq(hbSchema.invitation.id, invitationId), eq(hbSchema.invitation.status, 'pending')))
    .returning()
  return rows[0] ? { invitation: rows[0], token } : null
}

/** Withdraws a pending invitation; false when it was not pending any more. */
export async function revokeInvitation(invitationId: string): Promise<boolean> {
  const rows = await useDb().update(hbSchema.invitation).set({ status: 'canceled' })
    .where(and(eq(hbSchema.invitation.id, invitationId), eq(hbSchema.invitation.status, 'pending')))
    .returning({ id: hbSchema.invitation.id })
  return rows.length > 0
}

export async function findInvitation(invitationId: string): Promise<InvitationRow | null> {
  const rows = await useDb().select().from(hbSchema.invitation).where(eq(hbSchema.invitation.id, invitationId)).limit(1)
  return rows[0] ?? null
}

/** Invitations of the organization, newest first, with the inviter's name. Never the token or its hash. */
export async function listInvitations(organizationId: string) {
  const rows = await useDb()
    .select({
      id: hbSchema.invitation.id,
      email: hbSchema.invitation.email,
      role: hbSchema.invitation.role,
      userRole: hbSchema.invitation.userRole,
      status: hbSchema.invitation.status,
      expiresAt: hbSchema.invitation.expiresAt,
      createdAt: hbSchema.invitation.createdAt,
      hasLink: sql<boolean>`${hbSchema.invitation.tokenHash} is not null`,
      inviterId: hbSchema.invitation.inviterId,
      inviterName: hbSchema.user.name
    })
    .from(hbSchema.invitation)
    .leftJoin(hbSchema.user, eq(hbSchema.user.id, hbSchema.invitation.inviterId))
    .where(eq(hbSchema.invitation.organizationId, organizationId))
    .orderBy(desc(hbSchema.invitation.createdAt))
  return rows.map(row => ({ ...row, userRole: row.userRole || DEFAULT_ROLE }))
}

/** What the API returns for one invitation (no token hash). */
export function publicInvitation(row: InvitationRow) {
  return {
    id: row.id,
    organizationId: row.organizationId,
    email: row.email,
    role: row.role,
    userRole: row.userRole || DEFAULT_ROLE,
    status: row.status,
    expiresAt: row.expiresAt,
    createdAt: row.createdAt,
    inviterId: row.inviterId
  }
}

// ── Better-Auth hooks ───────────────────────────────────────────────────────

/** Better-Auth endpoint context as the database hooks receive it (null outside an endpoint). */
type EndpointContext = { path?: string; request?: unknown; body?: any; params?: any } | null | undefined

/**
 * Invitation that authorised the account being created in this request, keyed by the endpoint
 * context: the user row has no id yet when the gate runs, and the member row must exist before the
 * first session picks its organization.
 */
const authorisingInvitation = new WeakMap<object, string>()

function refuse(message: string): never {
  throw new APIError('FORBIDDEN', { message, code: 'INVITATION_REQUIRED' })
}

function providerOf(ctx: EndpointContext): string | null {
  const provider = ctx?.params?.id ?? ctx?.params?.providerId ?? ctx?.body?.provider
  return typeof provider === 'string' ? provider : null
}

/** Providers whose sign-in is bound to the organisation's own directory tenant. */
function directoryProviders(): string[] {
  const tenant = process.env.AZURE_AD_TENANT_ID || process.env.MICROSOFT_ENTRA_ID_TENANT_ID || process.env.AZURE_TENANT_ID
  // Without a configured tenant auth.ts falls back to a fictitious single tenant that signs nobody in.
  return tenant === undefined || isSingleTenantDirectory(tenant) ? ['microsoft'] : []
}

/**
 * `databaseHooks.user.create.before`: refuses every account that no invitation, directory tenant or
 * user administrator stands behind, gives an invited account the role its invitation names and a
 * directory account the role its directory groups map to (./directoryRoleMapping.ts).
 */
export async function gateAccountCreation(user: { email?: string | null; emailVerified?: boolean | null }, ctx: EndpointContext): Promise<{ data: Record<string, unknown> } | undefined> {
  const route = classifyAccountCreation({
    path: ctx?.path,
    viaHttp: !!ctx?.request,
    devMode: isExplicitDevMode(),
    providerId: providerOf(ctx),
    directoryProviders: directoryProviders()
  })
  if (route === 'administrator' || route === 'development') return
  if (route === 'directory') {
    // The directory tenant is the gate; the groups its token names decide the role (and nothing the
    // request carries does). Any other route ignores them: an invitation names its own role.
    const provisioning = await resolveDirectoryProvisioning(verifiedDirectoryGroups(ctx))
    if (!provisioning) return
    rememberDirectoryProvisioning(ctx, provisioning)
    return provisioning.role ? { data: { ...user, role: provisioning.role } } : undefined
  }
  if (route === 'refused') refuse(INVITATION_USE_MESSAGES.missing)

  let invitation: InvitationRow | null
  if (route === 'invitation-token') {
    const token = ctx?.body?.invitationToken
    if (!token) refuse(INVITATION_USE_MESSAGES.missing)
    invitation = await findInvitationByToken(token)
  } else {
    // The provider vouches for the address; an unverified one could be anybody's.
    if (user.emailVerified !== true) refuse(INVITATION_USE_MESSAGES.missing)
    invitation = await findPendingInvitationByEmail(user.email || '')
  }
  const refusal = evaluateInvitationUse(invitation as InvitationRecord | null, { email: user.email, tokenPresented: route === 'invitation-token' })
  if (refusal) refuse(INVITATION_USE_MESSAGES[refusal])

  if (ctx) authorisingInvitation.set(ctx, invitation!.id)
  return { data: { ...user, role: invitationUserRole(invitation!) } }
}

/** True when this request's account was created by an invitation (the directory role / group match is then skipped). */
export function createdByInvitation(ctx: EndpointContext): boolean {
  return !!ctx && authorisingInvitation.has(ctx)
}

/**
 * Consumes the invitation that authorised this request's account and adds the member row it names.
 * Runs before the first session is created (so the session starts in that organization) and again
 * after the user row is committed; the status change makes the second call a no-op.
 */
export async function redeemInvitationFor(userId: string | null | undefined, ctx: EndpointContext): Promise<void> {
  const invitationId = ctx ? authorisingInvitation.get(ctx) : undefined
  if (!invitationId || !userId) return
  const db = useDb()
  const accepted = await db.update(hbSchema.invitation).set({ status: 'accepted' })
    .where(and(eq(hbSchema.invitation.id, invitationId), eq(hbSchema.invitation.status, 'pending')))
    .returning()
  const invitation = accepted[0]
  if (!invitation) return
  const existing = await db.select({ id: hbSchema.member.id }).from(hbSchema.member)
    .where(and(eq(hbSchema.member.userId, userId), eq(hbSchema.member.organizationId, invitation.organizationId))).limit(1)
  if (!existing[0]) {
    await db.insert(hbSchema.member).values({ id: randomUUID(), organizationId: invitation.organizationId, userId, role: invitation.role || 'member', createdAt: new Date() })
  }
  await evictBackendSessionCacheForUser(userId)
}

/**
 * `hooks.before` part for `POST /sign-up/email` over HTTP: the invitation check of {@link gateAccountCreation}, run
 * before Better-Auth looks the address up. Better-Auth answers 422 "user already exists" before any database hook,
 * so an existing address and an unknown one got different answers without an invitation (security review r10 B-4:
 * account enumeration without signing in). Now both get the same invitation refusal; only the holder of a valid
 * invitation for that address reaches the existence check.
 */
export async function checkSignUpInvitation(ctx: EndpointContext): Promise<void> {
  if (ctx?.path !== '/sign-up/email' || !ctx?.request) return
  const route = classifyAccountCreation({ path: ctx.path, viaHttp: true, devMode: isExplicitDevMode() })
  if (route !== 'invitation-token') return
  const token = ctx?.body?.invitationToken
  if (!token) refuse(INVITATION_USE_MESSAGES.missing)
  const refusal = evaluateInvitationUse(await findInvitationByToken(token) as InvitationRecord | null, { email: ctx?.body?.email ?? '', tokenPresented: true })
  if (refusal) refuse(INVITATION_USE_MESSAGES[refusal])
}
