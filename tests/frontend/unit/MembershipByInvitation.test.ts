// @vitest-environment node
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { and, eq } from 'drizzle-orm'
import { openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'

/**
 * Security review r10 E3: an organisation manager added any existing account (another tenant's
 * engineer, by e-mail) to their organisation without that person's consent, which undid every
 * "own members only" rule. Existing accounts now join by accepting an invitation; only the
 * organisation administrators (platform administrators, plant director) add them directly.
 *
 * Real database (PGlite); only the Better-Auth session lookup is replaced.
 */
const state = vi.hoisted(() => ({ sessionUser: null as null | Record<string, unknown> }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.sessionUser ? { user: state.sessionUser, session: { token: 't' } } : null)) } }
}))

import { useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import { createInvitation, findInvitation } from '~~/server/utils/invitationStore'
import addMember from '~~/server/api/organizations/[id]/members.post'
import inviteMember from '~~/server/api/organizations/[id]/invitations/index.post'
import invitationPreview from '~~/server/api/invitations/[token].get'
import acceptInvitation from '~~/server/api/invitations/[token]/accept.post'

const ORG_A = 'org-e3-a'
const ORG_B = 'org-e3-b'
const ORIGINAL_ENV = { ...process.env }

const users = {
  manager: { id: 'e3-manager', name: 'A Manager', email: 'manager.a@factory.test', role: 'group_leader' },
  victim: { id: 'e3-victim', name: 'B Engineer', email: 'controls.engineer@tenant-b.test', role: 'controls_engineer' },
  platform: { id: 'e3-platform', name: 'Platform', email: 'platform@factory.test', role: 'heimdall_admin' },
  director: { id: 'e3-director', name: 'Director', email: 'director@factory.test', role: 'plant_director' },
  other: { id: 'e3-other', name: 'Other', email: 'other@tenant-b.test', role: 'technician' }
}

function event(user: Record<string, unknown> | null, options: { body?: unknown; params?: Record<string, string>; method?: string } = {}) {
  state.sessionUser = user ? { permissions: null, ...user } : null
  const method = options.method ?? 'POST'
  const headers: Record<string, string> = { 'content-type': 'application/json' }
  if (user) headers.cookie = 'better-auth.session_token=real-token.signature'
  return {
    method,
    context: { params: options.params ?? { id: ORG_A } },
    headers: new Headers(headers),
    node: { req: { headers, method, body: options.body ?? {} }, res: { setHeader() {}, getHeader() {} } },
    path: '/'
  } as any
}
const call = (handler: (e: any) => any, e: any) => Promise.resolve().then(() => handler(e))
const membersOf = (userId: string, organizationId: string) => useDb().select().from(hbSchema.member)
  .where(and(eq(hbSchema.member.userId, userId), eq(hbSchema.member.organizationId, organizationId)))

beforeAll(async () => {
  await openTestDatabase()
  const db = useDb()
  await db.insert(hbSchema.user).values(Object.values(users).map(u => ({ ...u, emailVerified: true })))
  await db.insert(hbSchema.organization).values([
    { id: ORG_A, name: 'Press Shop A', slug: 'press-shop-a', createdAt: new Date() },
    { id: ORG_B, name: 'Paint Shop B', slug: 'paint-shop-b', createdAt: new Date() }
  ])
  await db.insert(hbSchema.member).values([
    { id: 'm-e3-manager', organizationId: ORG_A, userId: users.manager.id, role: 'member', createdAt: new Date() },
    { id: 'm-e3-victim', organizationId: ORG_B, userId: users.victim.id, role: 'member', createdAt: new Date() }
  ])
}, TEST_DATABASE_STARTUP_TIMEOUT_MS)

beforeEach(() => {
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 204 })))
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

describe('POST /api/organizations/:id/members (direct add of an existing account)', () => {
  it('refuses an organisation manager, the same way for an existing and an unknown address', async () => {
    const existing = await call(addMember, event(users.manager, { body: { email: users.victim.email } })).catch(e => e)
    const unknown = await call(addMember, event(users.manager, { body: { email: 'nobody@nowhere.test' } })).catch(e => e)
    const byId = await call(addMember, event(users.manager, { body: { userId: users.victim.id } })).catch(e => e)
    for (const answer of [existing, unknown, byId]) {
      expect(answer).toMatchObject({ statusCode: 403 })
      expect(answer.statusMessage).toMatch(/invitation/i)
    }
    expect(existing.statusMessage).toBe(unknown.statusMessage)
    expect(await membersOf(users.victim.id, ORG_A)).toHaveLength(0)
  })

  it('still lets the organisation administrators (platform administrators, plant director) add an existing account', async () => {
    const res = await addMember(event(users.platform, { body: { email: users.other.email } }))
    expect(res).toMatchObject({ success: true })
    expect(await membersOf(users.other.id, ORG_A)).toHaveLength(1)
    const byDirector = await addMember(event(users.director, { body: { email: users.other.email }, params: { id: ORG_B } }))
    expect(byDirector).toMatchObject({ success: true })
  })
})

describe('inviting an existing account, and its acceptance', () => {
  it('issues an invitation for an address that has an account; it never changes that account\'s role', async () => {
    const res = await inviteMember(event(users.platform, { body: { email: users.victim.email, role: 'admin', userRole: 'technician' } }))
    expect(res).toMatchObject({ success: true, accountExists: true, invitation: { email: users.victim.email, role: 'admin', userRole: 'user' } })
    expect(typeof res.token).toBe('string')
    const byManager = await inviteMember(event(users.manager, { body: { email: users.victim.email } }))
    expect(byManager).toMatchObject({ success: true, accountExists: true })
  })

  it('tells the invitee to sign in and accept', async () => {
    const { token } = await createInvitation({ organizationId: ORG_A, email: users.victim.email, memberRole: 'member', userRole: 'user', inviterId: users.manager.id })
    const preview = await invitationPreview(event(null, { method: 'GET', params: { token } }))
    expect(preview).toMatchObject({ email: users.victim.email, organizationName: 'Press Shop A', accountExists: true })
  })

  it('adds the member only when the invited account itself accepts, once', async () => {
    const { invitation, token } = await createInvitation({ organizationId: ORG_A, email: users.victim.email, memberRole: 'admin', userRole: 'system_admin', inviterId: users.manager.id })
    const accept = (user: Record<string, unknown> | null) => call(acceptInvitation, event(user, { params: { token } })).catch(e => e)

    expect(await accept(null)).toMatchObject({ statusCode: 401 })
    expect(await accept(users.other)).toMatchObject({ statusCode: 403 })
    expect((await findInvitation(invitation.id))?.status).toBe('pending')
    expect(await membersOf(users.victim.id, ORG_A)).toHaveLength(0)

    const accepted = await accept(users.victim)
    expect(accepted).toMatchObject({ success: true, organizationId: ORG_A })
    const rows = await membersOf(users.victim.id, ORG_A)
    expect(rows).toHaveLength(1)
    expect(rows[0]).toMatchObject({ role: 'admin' })
    expect((await findInvitation(invitation.id))?.status).toBe('accepted')
    // The account's own role is untouched by whatever the invitation names.
    const victim = (await useDb().select().from(hbSchema.user).where(eq(hbSchema.user.id, users.victim.id)))[0]
    expect(victim?.role).toBe('controls_engineer')

    expect(await accept(users.victim)).toMatchObject({ statusCode: 410 })
    const unknownToken = await call(acceptInvitation, event(users.victim, { params: { token: 'x'.repeat(43) } })).catch(e => e)
    expect(unknownToken).toMatchObject({ statusCode: 404 })
  })

  it('accepting while already a member uses up the invitation without a second member row', async () => {
    const { invitation, token } = await createInvitation({ organizationId: ORG_B, email: users.victim.email, memberRole: 'member', userRole: 'user', inviterId: users.platform.id })
    expect(await acceptInvitation(event(users.victim, { params: { token } }))).toMatchObject({ success: true })
    expect(await membersOf(users.victim.id, ORG_B)).toHaveLength(1)
    expect((await findInvitation(invitation.id))?.status).toBe('accepted')
  })
})

describe('the sign-in page returns only to a path inside the app', () => {
  it('accepts internal paths and refuses other origins', async () => {
    const { safeReturnPath, signInReturningTo, invitationPath } = await import('~/utils/invitations')
    expect(safeReturnPath('/auth/signup?invitation=abc')).toBe('/auth/signup?invitation=abc')
    for (const bad of ['https://evil.test/', '//evil.test/x', '/\\evil.test', 'javascript:alert(1)', '/a\nb', '', undefined, 42]) {
      expect(safeReturnPath(bad), String(bad)).toBeNull()
    }
    expect(signInReturningTo(invitationPath('t o'))).toBe('/auth/login?redirect=%2Fauth%2Fsignup%3Finvitation%3Dt%2520o')
  })
})
