import { createCipheriv, createDecipheriv, createHmac, randomBytes } from 'node:crypto'
import { eq } from 'drizzle-orm'
import { useDb } from './db'
import * as hbSchema from '../database/drizzle/schema'
import { evaluateAdminAction } from './adminGuard'
import { DEFAULT_ROLE, isPlatformAdminRole, isUserAdminRole, normalizeRole, splitRoles } from '../../shared/roles'
import { userAdministrationNeedsDelegation } from '../../app/utils/adminRoleDelegation'
import { isExplicitDevMode } from './devMode'
import { isBanActive } from './banState'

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
 * Who may reach Studio at all (security review r10 E1): the platform administrators
 * (`system_admin`, `heimdall_admin`, `admin`), signed in to Heimdall itself. The caller is the user of
 * the request's Heimdall session (the main app's Better-Auth cookie), with role and suspension read
 * from the database on every request, reads included; Studio's own cookie only follows that session
 * (`studioHandler.ts` issues it for the caller) and is never enough on its own. So a ban, a demotion,
 * a revoked session or a sign-out ends Studio access at once, and Studio's own password sign-in
 * (no ban check, no MFA, no rate limit, and a password oracle: 403 for a right password, 401 for a
 * wrong one) is closed for everybody with one and the same answer.
 *
 * Studio's test-data and configuration tools (`/api/tools/*`, `/api/seed/*`, `seed-*`: they write
 * `.env` files, run migrations, export whole tables, mint tokens) exist only in development builds
 * with dev features on.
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
      return isPlatformAdminRole(caller.role) ? null : 'Only Heimdall administrators may change organizations in Identity Studio.'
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

async function loadUserRole(userId: string): Promise<StudioAppCaller | null> {
  const rows = await useDb()
    .select({ id: hbSchema.user.id, role: hbSchema.user.role, banned: hbSchema.user.banned, banExpires: hbSchema.user.banExpires, email: hbSchema.user.email, name: hbSchema.user.name })
    .from(hbSchema.user)
    .where(eq(hbSchema.user.id, userId))
    .limit(1)
  const row = rows[0]
  return row ? { id: row.id, role: normalizeRole(row.role) || DEFAULT_ROLE, banned: isBanActive(row), email: row.email, name: row.name } : null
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

/** A Heimdall user as Studio sees them: role and suspension as the database has them now. */
export interface StudioAppCaller extends StudioCaller {
  banned: boolean
  email?: string
  name?: string
}

export interface StudioRequestDecision {
  /** 200 pass on; 302 send the browser to the app's sign-in; 401 / 403 / 404 refuse. */
  status: 200 | 302 | 401 | 403 | 404
  reason?: string
}

const STUDIO_PLATFORM_ADMINS_ONLY = 'Identity Studio is for platform administrators.'

/** Studio's static files: no data, served to anybody (the sign-in redirect needs none of them). */
const STUDIO_STATIC_FILES = new Set(['/vite.svg', '/favicon.svg', '/logo.png', '/shaders.png'])

/**
 * Where better-auth-studio routes a request (its `core/handler.js`): `static` files, the SPA `page`, or an API
 * call with the API path Studio will route it to. Studio also answers `/auth/...` as `/api/auth/...` and any
 * other non-HTML request as `/api` + path, so the decision has to follow the same mapping, or an alias would
 * pass as a page.
 */
export function studioRequestTarget(path: string, wantsHtml: boolean): { kind: 'static' } | { kind: 'page' } | { kind: 'api'; apiPath: string } {
  const p = path || '/'
  if (p.startsWith('/assets/') || STUDIO_STATIC_FILES.has(p)) return { kind: 'static' }
  if (p.startsWith('/api/')) return { kind: 'api', apiPath: p }
  if (p === '/auth' || p.startsWith('/auth/')) return { kind: 'api', apiPath: `/api${p}` }
  if (p === '/' || p === '/login' || p === '/access-denied' || wantsHtml) return { kind: 'page' }
  return { kind: 'api', apiPath: `/api${p}` }
}

/** Studio's own sign-in paths: closed, Studio uses the Heimdall sign-in (rate limit, ban check, MFA). */
const STUDIO_OWN_SIGN_IN = ['/api/auth/sign-in', '/api/auth/oauth']

/** The one answer to Studio's own sign-in, whoever asks and whatever the password. */
export const STUDIO_SIGN_IN_CLOSED = 'Identity Studio uses your Heimdall sign-in: sign in to Heimdall as a platform administrator, then open Identity Studio again.'

/** Test-data and configuration tools: development builds with dev features on only. */
export function isStudioToolPath(apiPath: string): boolean {
  const segments = apiPath.split('/').filter(Boolean)
  return segments[1] === 'tools' || segments[1] === 'seed' || segments.some(s => s.startsWith('seed-'))
}

/** Studio is a platform administration tool: system, Heimdall and platform administrators, not suspended. */
export function mayUseStudio(caller: StudioAppCaller | null): caller is StudioAppCaller {
  return !!caller && !caller.banned && isPlatformAdminRole(caller.role)
}

/**
 * Decides one Studio request for the Heimdall caller (`null` without a Heimdall session): static files pass;
 * pages send a signed-out browser to the app's sign-in and refuse everyone but platform administrators; the
 * API refuses Studio's own sign-in to everybody alike, needs a platform administrator for everything else,
 * keeps the tools to development builds and applies {@link evaluateStudioWrite} to writes.
 */
export async function authorizeStudioRequest(input: {
  method: string
  path: string
  body: unknown
  wantsHtml: boolean
  caller: StudioAppCaller | null
}): Promise<StudioRequestDecision> {
  const target = studioRequestTarget(input.path, input.wantsHtml)
  if (target.kind === 'static') return { status: 200 }
  if (target.kind === 'page') {
    if (!input.caller) return { status: 302 }
    return mayUseStudio(input.caller) ? { status: 200 } : { status: 403, reason: STUDIO_PLATFORM_ADMINS_ONLY }
  }

  const apiPath = target.apiPath.split('?')[0]!
  if (STUDIO_OWN_SIGN_IN.some(p => apiPath === p || apiPath.startsWith(`${p}/`))) return { status: 404, reason: STUDIO_SIGN_IN_CLOSED }
  if (!input.caller) return { status: 401, reason: 'Sign in to Heimdall to use Identity Studio.' }
  if (!mayUseStudio(input.caller)) return { status: 403, reason: STUDIO_PLATFORM_ADMINS_ONLY }
  if (isStudioToolPath(apiPath)) {
    if (!isExplicitDevMode()) return { status: 404, reason: 'Identity Studio tools exist in development builds only.' }
    if (!splitRoles(input.caller.role).includes('system_admin')) return { status: 403, reason: 'Only system administrators may use this Identity Studio function.' }
  }

  const request = classifyStudioRequest(input.method, apiPath, input.body)
  if (request.kind === 'read' || request.kind === 'public') return { status: 200 }

  let targetUser: { id: string | null; role: unknown } | undefined
  if (request.kind === 'user' && request.targetId) {
    const found = await loadUserRole(request.targetId)
    targetUser = { id: found?.id ?? null, role: found?.role }
  } else if (request.kind === 'session') {
    const found = await loadSessionUserRole(request.sessionId)
    if (!found) return { status: 403, reason: 'Unknown session.' }
    targetUser = { id: found.id, role: found.role }
  }

  const reason = evaluateStudioWrite(request, { id: input.caller.id, role: input.caller.role }, targetUser)
  return reason ? { status: 403, reason } : { status: 200 }
}

/** The Heimdall user behind a session, with role and suspension read from the database now. */
export async function loadStudioCaller(userId: string | null | undefined): Promise<StudioAppCaller | null> {
  return userId ? await loadUserRole(userId) : null
}

/**
 * A better-auth-studio session cookie for the caller, in the format {@link decryptStudioSession} reads (Studio's
 * `createStudioSession` + `encryptSession`). Studio's own API checks still look for its cookie; the BFF issues it
 * for the Heimdall caller instead of Studio's password sign-in. Short-lived: the Heimdall session decides anyway.
 */
export function encryptStudioSession(caller: { id: string; role: string; email?: string; name?: string }, secret: string, now = Date.now()): string {
  const session = {
    userId: caller.id,
    email: (caller.email ?? '').slice(0, 255),
    name: (caller.name ?? '').slice(0, 100),
    role: caller.role,
    issuedAt: now,
    expiresAt: now + STUDIO_COOKIE_LIFETIME_MS
  }
  const key = createHmac('sha256', secret).update('studio-session-key').digest()
  const iv = randomBytes(STUDIO_IV_BYTES)
  const cipher = createCipheriv('aes-256-gcm', key, iv)
  const encrypted = Buffer.concat([cipher.update(JSON.stringify(session), 'utf8'), cipher.final()])
  return Buffer.concat([iv, cipher.getAuthTag(), encrypted]).toString('base64url')
}

/** Lifetime of a Studio cookie the BFF issues (Studio's own default is 7 days). */
export const STUDIO_COOKIE_LIFETIME_MS = 60 * 60 * 1000

/**
 * Field names whose values are credentials or secrets anywhere in a Studio answer: session tokens (the backend
 * takes a raw session token as a bearer), password hashes, OAuth tokens and client secrets, MFA secrets and
 * backup codes, API keys. Compared case-insensitively.
 */
const STUDIO_SECRET_FIELDS = new Set([
  'token', 'sessiontoken', 'password', 'passwordhash', 'accesstoken', 'refreshtoken', 'idtoken',
  'secret', 'clientsecret', 'secretencrypted', 'backupcodes', 'apikey', 'privatekey', 'twofactorsecret'
])

/** `postgres://user:password@host/db` -> `postgres://user:[redacted]@host/db`. */
function redactUrlPassword(value: string): string {
  return value.replace(/^([a-z][a-z0-9+.-]{0,30}:\/\/[^/@:\s]{0,200}):[^/@\s]{1,500}@/i, '$1:[redacted]@')
}

export const STUDIO_REDACTED = '[redacted]'

/**
 * A copy of a Studio JSON answer with every secret field's value replaced by {@link STUDIO_REDACTED} (kept as
 * `null` when it was empty) and passwords removed from URLs. Applied to every Studio API answer.
 */
export function scrubStudioSecrets(value: unknown, depth = 0): unknown {
  if (depth > 64) return null
  if (typeof value === 'string') return redactUrlPassword(value)
  if (Array.isArray(value)) return value.map(item => scrubStudioSecrets(item, depth + 1))
  if (!value || typeof value !== 'object') return value
  const out: Record<string, unknown> = {}
  for (const [key, field] of Object.entries(value as Record<string, unknown>)) {
    if (STUDIO_SECRET_FIELDS.has(key.toLowerCase())) out[key] = field === null || field === undefined || field === '' ? field : STUDIO_REDACTED
    else out[key] = scrubStudioSecrets(field, depth + 1)
  }
  return out
}

/**
 * The user a Studio write suspends, or `null`: `POST /api/users/:id/ban`, `POST /api/admin/ban-user` and an update
 * that sets `banned: true`. Studio writes the flag through the raw adapter and deletes no session, so the BFF ends
 * the user's sessions after such a write succeeds (security review r10 B-2).
 */
export function studioBanTarget(method: string, path: string, body: unknown, wantsHtml = false): string | null {
  const target = studioRequestTarget(path, wantsHtml)
  if (target.kind !== 'api' || method.toUpperCase() === 'GET') return null
  const data = bodyRecord(body)
  const [, area, id, sub] = target.apiPath.split('?')[0]!.split('/').filter(Boolean)
  if (area === 'users' && id && sub === 'ban') return decodeURIComponent(id)
  if (area === 'admin' && id === 'ban-user' && typeof data.userId === 'string') return data.userId
  if (area === 'users' && id && !sub && (data.banned === true || data.data?.banned === true)) return decodeURIComponent(id)
  return null
}
