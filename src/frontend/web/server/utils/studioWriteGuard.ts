import { createDecipheriv, createHmac } from 'node:crypto'
import { eq } from 'drizzle-orm'
import { useDb } from './db'
import * as hbSchema from '../database/drizzle/schema'
import { evaluateAdminAction } from './adminGuard'
import { DEFAULT_ROLE, isOrganizationAdminRole, isUserAdminRole, normalizeRole, splitRoles } from '../../app/utils/roles'
import { userAdministrationNeedsDelegation } from '../../app/utils/adminRoleDelegation'

/**
 * Write guard for Identity Studio (better-auth-studio, mounted at `/admin/studio`).
 *
 * Studio admits the roles in `studio.config.ts` (`access.roles`, which includes `it_admin`) and then
 * writes users, roles, sessions and organisations straight through the database adapter - past
 * Better-Auth's admin endpoints and therefore past `adminEscalationGuard`. An IT administrator
 * could make anyone (themselves included) a `system_admin`. Every Studio mutation now has to pass
 * the same rules as the admin endpoints:
 *
 *   - users, roles, bans, passwords, sessions: a user-administrator role (USER_ADMIN_ROLES) plus
 *     `evaluateAdminAction` (no own role change, rank rule for grants and for the target user);
 *   - organisations, members, teams, invitations: a Heimdall administrator (they manage every
 *     organisation; Studio is not scoped to the caller's memberships);
 *   - seeding, tools (secret / env writers, migrations, exports) and anything not listed:
 *     `system_admin` only.
 *
 * The caller is the user of the Studio session cookie, with role and suspension read from the
 * database on every write (the cookie's own role snapshot can be days old). Reads stay with Studio's
 * own access check.
 */

/** better-auth-studio's session cookie (utils/session.js). */
export const STUDIO_COOKIE_NAME = 'better_auth_studio_session'
const STUDIO_IV_BYTES = 16
const STUDIO_TAG_BYTES = 16
const SAFE_METHODS = new Set(['GET', 'HEAD', 'OPTIONS'])

export interface StudioCaller {
  id: string
  role: string
}

/** What a Studio request asks to do, classified by path (relative to the Studio base path). */
export type StudioWriteKind =
  | { kind: 'read' }
  | { kind: 'public' }
  | { kind: 'user'; targetId: string | null; requestedRole: unknown; createsUser: boolean }
  | { kind: 'session'; sessionId: string }
  | { kind: 'organization' }
  | { kind: 'system' }

/**
 * Decrypts a better-auth-studio session cookie (AES-256-GCM, key HMAC-SHA-256(secret,
 * "studio-session-key"), `iv | tag | ciphertext` base64url) - the format of better-auth-studio
 * 1.1.x. A cookie that does not decrypt (other version, forged, expired) yields `null`, so writes
 * fail closed.
 */
export function decryptStudioSession(token: string | undefined, secret: string): { userId: string; expiresAt: number } | null {
  if (!token) return null
  try {
    const key = createHmac('sha256', secret).update('studio-session-key').digest()
    const combined = Buffer.from(decodeURIComponent(token), 'base64url')
    const iv = combined.subarray(0, STUDIO_IV_BYTES)
    const tag = combined.subarray(STUDIO_IV_BYTES, STUDIO_IV_BYTES + STUDIO_TAG_BYTES)
    const decipher = createDecipheriv('aes-256-gcm', key, iv)
    decipher.setAuthTag(tag)
    const plain = Buffer.concat([decipher.update(combined.subarray(STUDIO_IV_BYTES + STUDIO_TAG_BYTES)), decipher.final()])
    const session = JSON.parse(plain.toString('utf8'))
    if (typeof session?.userId !== 'string' || typeof session?.expiresAt !== 'number') return null
    if (session.expiresAt <= Date.now()) return null
    return { userId: session.userId, expiresAt: session.expiresAt }
  } catch {
    return null
  }
}

function bodyRecord(body: unknown): Record<string, any> {
  return body && typeof body === 'object' ? body as Record<string, any> : {}
}

/** Classifies a Studio API request. `path` is relative to the Studio base path, without query. */
export function classifyStudioRequest(method: string, path: string, body: unknown): StudioWriteKind {
  if (SAFE_METHODS.has(method.toUpperCase())) return { kind: 'read' }
  const data = bodyRecord(body)
  const segments = path.split('/').filter(Boolean)
  if (segments[0] !== 'api') return { kind: 'system' }
  const [, area, id, sub] = segments

  if (area === 'auth' || (area === 'geo' && id === 'resolve')) return { kind: 'public' }
  if (area === 'tools' || area === 'seed') return { kind: 'system' }

  if (area === 'users') {
    // Seeding accounts / sessions for a user is a test-data tool, not administration.
    if (sub?.startsWith('seed-')) return { kind: 'system' }
    if (!id) {
      return { kind: 'user', targetId: null, requestedRole: data.role ?? data.data?.role ?? DEFAULT_ROLE, createsUser: true }
    }
    const requestedRole = Object.prototype.hasOwnProperty.call(data, 'role') ? data.role : undefined
    return { kind: 'user', targetId: decodeURIComponent(id), requestedRole, createsUser: false }
  }
  if (area === 'admin' && (id === 'ban-user' || id === 'unban-user')) {
    return { kind: 'user', targetId: typeof data.userId === 'string' ? data.userId : null, requestedRole: undefined, createsUser: false }
  }
  if (area === 'sessions' && id) return { kind: 'session', sessionId: decodeURIComponent(id) }
  if (area === 'organizations' || area === 'members' || area === 'teams' || area === 'team-members' || area === 'invitations') {
    if (sub?.startsWith('seed-')) return { kind: 'system' }
    return { kind: 'organization' }
  }
  return { kind: 'system' }
}

/**
 * The reason a Studio request must be refused, or `null`. `targetRole` is the current role of the
 * user a `user` / `session` request acts on (resolved by the caller).
 */
export function evaluateStudioWrite(request: StudioWriteKind, caller: StudioCaller, target?: { id: string | null; role: unknown }): string | null {
  const isSystemAdmin = splitRoles(caller.role).includes('system_admin')
  switch (request.kind) {
    case 'read':
    case 'public':
      return null
    case 'system':
      return isSystemAdmin ? null : 'Only system administrators may use this Identity Studio function.'
    case 'organization':
      return isOrganizationAdminRole(caller.role) ? null : 'Only Heimdall administrators may change organizations in Identity Studio.'
    case 'user':
    case 'session': {
      if (!isUserAdminRole(caller.role)) return 'Your role may not administer users.'
      // Engineering administrators depend on the Admin Role Delegation switch, which Studio cannot
      // read as them; they administer users in the main app (adminGuard.ts) instead.
      if (userAdministrationNeedsDelegation(caller.role)) return 'In Identity Studio only platform administrators administer users.'
      if (request.kind === 'user' && !request.createsUser && !target?.id) return 'Unknown user.'
      return evaluateAdminAction({
        path: `studio:${request.kind}`,
        actorId: caller.id,
        actorRole: caller.role,
        targetId: target?.id ?? null,
        targetRole: target?.role,
        requestedRole: request.kind === 'user' ? request.requestedRole : undefined
      })
    }
  }
}

async function loadUserRole(userId: string): Promise<{ id: string; role: string; banned: boolean } | null> {
  const rows = await useDb()
    .select({ id: hbSchema.user.id, role: hbSchema.user.role, banned: hbSchema.user.banned })
    .from(hbSchema.user)
    .where(eq(hbSchema.user.id, userId))
    .limit(1)
  const row = rows[0]
  return row ? { id: row.id, role: normalizeRole(row.role) || DEFAULT_ROLE, banned: row.banned === true } : null
}

async function loadSessionUserRole(sessionId: string): Promise<{ id: string; role: string } | null> {
  const rows = await useDb()
    .select({ id: hbSchema.user.id, role: hbSchema.user.role })
    .from(hbSchema.session)
    .innerJoin(hbSchema.user, eq(hbSchema.session.userId, hbSchema.user.id))
    .where(eq(hbSchema.session.id, sessionId))
    .limit(1)
  const row = rows[0]
  return row ? { id: row.id, role: normalizeRole(row.role) || DEFAULT_ROLE } : null
}

export interface StudioWriteDecision {
  status: 200 | 401 | 403
  reason?: string
}

/**
 * Decides one Studio request: 200 to pass it on, 401 without a valid Studio session (writes only),
 * 403 when the rules above refuse it.
 */
export async function authorizeStudioRequest(input: {
  method: string
  path: string
  body: unknown
  sessionCookie: string | undefined
  secret: string
}): Promise<StudioWriteDecision> {
  const request = classifyStudioRequest(input.method, input.path, input.body)
  if (request.kind === 'read' || request.kind === 'public') return { status: 200 }

  const session = decryptStudioSession(input.sessionCookie, input.secret)
  const caller = session ? await loadUserRole(session.userId) : null
  if (!caller || caller.banned) return { status: 401, reason: 'Identity Studio session required.' }

  let target: { id: string | null; role: unknown } | undefined
  if (request.kind === 'user' && request.targetId) {
    const found = await loadUserRole(request.targetId)
    target = { id: found?.id ?? null, role: found?.role }
  } else if (request.kind === 'session') {
    const found = await loadSessionUserRole(request.sessionId)
    if (!found) return { status: 403, reason: 'Unknown session.' }
    target = { id: found.id, role: found.role }
  }

  const reason = evaluateStudioWrite(request, { id: caller.id, role: caller.role }, target)
  return reason ? { status: 403, reason } : { status: 200 }
}
