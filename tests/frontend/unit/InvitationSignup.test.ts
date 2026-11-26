// @vitest-environment node
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { eq } from 'drizzle-orm'
import { openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'
import { auth } from '~~/server/utils/auth'
import { useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import { getPlantUsers } from '~~/server/utils/datasetLoader'
import {
  INVITATION_TTL_MS, classifyAccountCreation, evaluateInvitationAction, evaluateInvitationUse, generateInvitationToken,
  hashInvitationToken, invitationUserRole, isInvitationTokenShaped, isSingleTenantDirectory, mayInviteUsers
} from '~~/server/utils/invitationRules'
import { createInvitation, findInvitation, findInvitationByToken, listInvitations, reissueInvitation, revokeInvitation } from '~~/server/utils/invitationStore'
import { isPublicApiPath } from '~~/server/middleware/03.apiAuth'

/**
 * Accounts by invitation only: the rules (who may invite, the role ceiling, when a link works) and
 * the real Better-Auth configuration of server/utils/auth.ts against the in-memory test database,
 * reached over HTTP the way a browser reaches /api/auth/sign-up/email.
 */

beforeAll(openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS)

beforeEach(() => {
  // Session-cache eviction calls the backend; keep it local.
  vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 204 })))
})
afterEach(() => { vi.unstubAllGlobals() })

const actor = (role: string, permissions?: string) => ({ id: 'u-inviter', role, permissions })
const NOW = new Date('2026-11-16T12:00:00Z')
const invitation = (over: Record<string, unknown> = {}) => ({
  id: 'inv-1', organizationId: 'org-a', email: 'new.hire@factory.test', role: 'member', userRole: 'user', status: 'pending',
  expiresAt: new Date(NOW.getTime() + 60_000), ...over
})

describe('who may invite, and with which roles', () => {
  it('lets organisation managers invite into the organizations they belong to, and platform administrators into any', () => {
    for (const role of ['group_leader', 'manager', 'plant_engineering_manager', 'engineering_admin']) {
      expect(evaluateInvitationAction(actor(role), { actorMemberRole: 'member', memberRole: 'member', userRole: 'user' }), role).toBeNull()
      expect(evaluateInvitationAction(actor(role), { actorMemberRole: null, memberRole: 'member', userRole: 'user' }), role).toMatch(/member of/)
    }
    expect(evaluateInvitationAction(actor('technician', 'organizations.manage'), { actorMemberRole: 'admin', memberRole: 'member', userRole: 'user' })).toBeNull()
    for (const role of ['system_admin', 'heimdall_admin', 'admin']) {
      expect(evaluateInvitationAction(actor(role), { actorMemberRole: null, memberRole: 'owner', userRole: 'user' }), role).toBeNull()
    }
  })

  it('refuses the plant director (no auth management) and everyone without the organization right', () => {
    expect(mayInviteUsers('plant_director')).toBe(false)
    expect(evaluateInvitationAction(actor('plant_director'), { actorMemberRole: 'owner', memberRole: 'member', userRole: 'user' })).toMatch(/plant director/)
    // An explicit grant does not turn the plant director into an account manager either.
    expect(evaluateInvitationAction(actor('plant_director', 'organizations.manage'), { actorMemberRole: 'owner', memberRole: 'member', userRole: 'user' })).toMatch(/plant director/)
    for (const role of ['technician', 'shift_leader', 'lead_engineer', 'it_admin', 'operator', 'user']) {
      expect(evaluateInvitationAction(actor(role), { actorMemberRole: 'owner', memberRole: 'member', userRole: 'user' }), role).toMatch(/OrganizationManagement/)
    }
  })

  it('keeps the member-role limits of adding a member', () => {
    expect(evaluateInvitationAction(actor('group_leader'), { actorMemberRole: 'admin', memberRole: 'owner', userRole: 'user' })).toMatch(/owner/)
    expect(evaluateInvitationAction(actor('group_leader'), { actorMemberRole: 'owner', memberRole: 'owner', userRole: 'user' })).toBeNull()
    expect(evaluateInvitationAction(actor('group_leader'), { actorMemberRole: 'owner', memberRole: 'superuser', userRole: 'user' })).toMatch(/Unknown member role/)
  })

  it('never grants a role above what the inviter could assign to an existing account', () => {
    const on = { heimdallAdminIsPseudoItAdmin: false, allowEngineeringAdminUserCreation: true }
    // Organisation managers assign no roles: the account starts as `user`.
    for (const role of ['group_leader', 'manager', 'plant_engineering_manager']) {
      expect(evaluateInvitationAction(actor(role), { actorMemberRole: 'owner', memberRole: 'member', userRole: 'technician' }), role).toMatch(/user administrators/)
      expect(evaluateInvitationAction(actor(role), { actorMemberRole: 'owner', memberRole: 'member', userRole: 'system_admin' }), role).toMatch(/user administrators/)
    }
    // Platform administrators: below their rank, or at it for system / Heimdall administrators.
    expect(evaluateInvitationAction(actor('heimdall_admin'), { actorMemberRole: null, memberRole: 'member', userRole: 'technician' })).toBeNull()
    expect(evaluateInvitationAction(actor('heimdall_admin'), { actorMemberRole: null, memberRole: 'member', userRole: 'heimdall_admin' })).toBeNull()
    expect(evaluateInvitationAction(actor('heimdall_admin'), { actorMemberRole: null, memberRole: 'member', userRole: 'system_admin' })).toMatch(/may not grant/)
    expect(evaluateInvitationAction(actor('admin'), { actorMemberRole: null, memberRole: 'member', userRole: 'heimdall_admin' })).toMatch(/may not grant/)
    expect(evaluateInvitationAction(actor('system_admin'), { actorMemberRole: null, memberRole: 'member', userRole: 'system_admin' })).toBeNull()
    // Engineering administrators only while the delegation switch is on, and never laterally.
    expect(evaluateInvitationAction(actor('engineering_admin'), { actorMemberRole: 'member', memberRole: 'member', userRole: 'technician' })).toMatch(/user administrators/)
    expect(evaluateInvitationAction(actor('engineering_admin'), { actorMemberRole: 'member', memberRole: 'member', userRole: 'technician', delegation: on })).toBeNull()
    expect(evaluateInvitationAction(actor('engineering_admin'), { actorMemberRole: 'member', memberRole: 'member', userRole: 'it_admin', delegation: on })).toMatch(/may not grant/)
    // One known role only.
    expect(evaluateInvitationAction(actor('system_admin'), { actorMemberRole: null, memberRole: 'member', userRole: 'wizard' })).toMatch(/one known/)
    expect(evaluateInvitationAction(actor('system_admin'), { actorMemberRole: null, memberRole: 'member', userRole: 'user,system_admin' })).toMatch(/one known/)
  })
})

describe('when an invitation creates an account', () => {
  it('needs a pending, unexpired invitation for the same address', () => {
    expect(evaluateInvitationUse(null, { tokenPresented: false })).toBe('missing')
    expect(evaluateInvitationUse(null, { email: 'x@factory.test' })).toBe('unknown')
    expect(evaluateInvitationUse(invitation(), { email: 'New.Hire@Factory.test ', now: NOW })).toBeNull()
    expect(evaluateInvitationUse(invitation(), { email: 'someone.else@factory.test', now: NOW })).toBe('wrong-email')
    expect(evaluateInvitationUse(invitation({ status: 'accepted' }), { email: 'new.hire@factory.test', now: NOW })).toBe('used')
    expect(evaluateInvitationUse(invitation({ status: 'canceled' }), { email: 'new.hire@factory.test', now: NOW })).toBe('revoked')
    expect(evaluateInvitationUse(invitation({ expiresAt: NOW }), { email: 'new.hire@factory.test', now: NOW })).toBe('expired')
    expect(evaluateInvitationUse(invitation({ expiresAt: 'not a date' }), { now: NOW })).toBe('expired')
  })

  it('creates the account with the role the invitation names, or `user`', () => {
    expect(invitationUserRole({ userRole: 'technician' })).toBe('technician')
    expect(invitationUserRole({ userRole: null })).toBe('user')
    expect(invitationUserRole({ userRole: 'wizard' })).toBe('user')
  })

  it('stores only a hash of the 256-bit link token', () => {
    const token = generateInvitationToken()
    expect(isInvitationTokenShaped(token)).toBe(true)
    expect(isInvitationTokenShaped('short')).toBe(false)
    expect(isInvitationTokenShaped(undefined)).toBe(false)
    expect(hashInvitationToken(token)).toMatch(/^[0-9a-f]{64}$/)
    expect(hashInvitationToken(token)).not.toContain(token)
    expect(generateInvitationToken()).not.toBe(token)
  })
})

describe('every account-creating path is classified, and the rest refused', () => {
  const directoryProviders = ['microsoft']
  it('sign-up over HTTP needs an invitation token; server-side seeding exists only in development builds', () => {
    expect(classifyAccountCreation({ path: '/sign-up/email', viaHttp: true, devMode: true })).toBe('invitation-token')
    expect(classifyAccountCreation({ path: '/sign-up/email', viaHttp: true, devMode: false })).toBe('invitation-token')
    expect(classifyAccountCreation({ path: '/sign-up/email', viaHttp: false, devMode: true })).toBe('development')
    expect(classifyAccountCreation({ path: '/sign-up/email', viaHttp: false, devMode: false })).toBe('refused')
    expect(classifyAccountCreation({ path: '', viaHttp: false, devMode: true })).toBe('development')
    expect(classifyAccountCreation({ path: null, viaHttp: false, devMode: false })).toBe('refused')
  })

  it('single sign-on: the organisation\'s own directory tenant is the gate, any other provider needs an invitation', () => {
    for (const path of ['/callback/:id', '/sign-in/social']) {
      expect(classifyAccountCreation({ path, viaHttp: true, devMode: false, providerId: 'microsoft', directoryProviders })).toBe('directory')
      expect(classifyAccountCreation({ path, viaHttp: true, devMode: false, providerId: 'github', directoryProviders })).toBe('invitation-email')
      expect(classifyAccountCreation({ path, viaHttp: true, devMode: false, providerId: 'google', directoryProviders })).toBe('invitation-email')
      // A multi-tenant Microsoft sign-in is no gate.
      expect(classifyAccountCreation({ path, viaHttp: true, devMode: false, providerId: 'microsoft', directoryProviders: [] })).toBe('invitation-email')
    }
    expect(isSingleTenantDirectory('5f1c2d3e-0000-4000-8000-000000000001')).toBe(true)
    for (const tenant of ['common', 'organizations', 'Consumers', '', undefined]) expect(isSingleTenantDirectory(tenant), String(tenant)).toBe(false)
  })

  it('user administrators create accounts through the guarded admin endpoint; unknown paths create none', () => {
    expect(classifyAccountCreation({ path: '/admin/create-user', viaHttp: true, devMode: false })).toBe('administrator')
    for (const path of ['/sign-in/anonymous', '/sign-up/phone-number', '/magic-link/verify', '/something/new']) {
      expect(classifyAccountCreation({ path, viaHttp: true, devMode: true }), path).toBe('refused')
    }
  })
})

describe('sign-up through Better-Auth (server/utils/auth.ts) over HTTP', () => {
  const ORG = 'org-invite-test'
  const INVITER = 'usr-inviter'

  beforeAll(async () => {
    const db = useDb()
    await db.insert(hbSchema.user).values({ id: INVITER, name: 'Inviter', email: 'inviter@factory.test', emailVerified: true, role: 'heimdall_admin' })
    await db.insert(hbSchema.organization).values({ id: ORG, name: 'Press Shop', slug: 'press-shop', createdAt: new Date() })
  })

  const signUp = (body: Record<string, unknown>) => auth.handler(new Request('http://localhost:3000/api/auth/sign-up/email', {
    method: 'POST',
    headers: { 'content-type': 'application/json', origin: 'http://localhost:3000' },
    body: JSON.stringify({ name: 'New Hire', password: 'Password-123456', ...body })
  }))
  const userByEmail = async (email: string) => (await useDb().select().from(hbSchema.user).where(eq(hbSchema.user.email, email)))[0]
  const invite = (email: string, over: Partial<{ memberRole: string; userRole: string }> = {}, now?: Date) =>
    createInvitation({ organizationId: ORG, email, memberRole: over.memberRole ?? 'member', userRole: over.userRole ?? 'user', inviterId: INVITER }, now)

  it('refuses a sign-up without an invitation and creates nothing', async () => {
    const res = await signUp({ email: 'walk.in@factory.test', username: 'walkin' })
    expect(res.status).toBe(403)
    expect(await res.json()).toMatchObject({ code: 'INVITATION_REQUIRED', message: expect.stringMatching(/invitation only/) })
    expect(await userByEmail('walk.in@factory.test')).toBeUndefined()
  })

  it('answers an existing address and an unknown one alike without a valid invitation (security review r10 B-4)', async () => {
    // The inviter's address exists; Better-Auth used to answer 422 "user already exists" for it.
    for (const body of [{}, { invitationToken: generateInvitationToken() }]) {
      const existing = await signUp({ email: 'inviter@factory.test', ...body })
      const unknown = await signUp({ email: 'nobody.here@factory.test', ...body })
      expect(existing.status).toBe(unknown.status)
      expect(await existing.json()).toEqual(await unknown.json())
    }
  })

  it('does not answer whether a user name is taken', async () => {
    const res = await auth.handler(new Request('http://localhost:3000/api/auth/is-username-available', {
      method: 'POST',
      headers: { 'content-type': 'application/json', origin: 'http://localhost:3000' },
      body: JSON.stringify({ username: 'inviter' })
    }))
    expect(res.status).toBe(404)
  })

  it('refuses an unknown token, another address, an expired and a withdrawn invitation', async () => {
    expect((await signUp({ email: 'a@factory.test', invitationToken: generateInvitationToken() })).status).toBe(403)

    const forB = await invite('b@factory.test')
    const wrong = await signUp({ email: 'not.b@factory.test', invitationToken: forB.token })
    expect(wrong.status).toBe(403)
    expect((await wrong.json()).message).toMatch(/different e-mail/)

    const expired = await invite('c@factory.test', {}, new Date(Date.now() - INVITATION_TTL_MS - 1000))
    const late = await signUp({ email: 'c@factory.test', invitationToken: expired.token })
    expect(late.status).toBe(403)
    expect((await late.json()).message).toMatch(/expired/)

    const withdrawn = await invite('d@factory.test')
    expect(await revokeInvitation(withdrawn.invitation.id)).toBe(true)
    expect(await revokeInvitation(withdrawn.invitation.id)).toBe(false)
    const gone = await signUp({ email: 'd@factory.test', invitationToken: withdrawn.token })
    expect(gone.status).toBe(403)
    expect((await gone.json()).message).toMatch(/withdrawn/)

    for (const email of ['a@factory.test', 'not.b@factory.test', 'c@factory.test', 'd@factory.test']) expect(await userByEmail(email), email).toBeUndefined()
    // Refused attempts consume nothing.
    expect((await findInvitation(forB.invitation.id))?.status).toBe('pending')
  })

  it('creates the account with the invited role in the invited organization, signs it in there, and consumes the invitation', async () => {
    const { invitation: created, token } = await invite('new.hire@factory.test', { memberRole: 'admin', userRole: 'technician' })
    const res = await signUp({ email: 'New.Hire@factory.test', username: 'newhire', invitationToken: token })
    expect(res.status).toBe(200)

    const user = await userByEmail('new.hire@factory.test')
    expect(user).toMatchObject({ role: 'technician', username: 'newhire' })
    const members = await useDb().select().from(hbSchema.member).where(eq(hbSchema.member.userId, user!.id))
    expect(members).toHaveLength(1)
    expect(members[0]).toMatchObject({ organizationId: ORG, role: 'admin' })
    expect((await findInvitation(created.id))?.status).toBe('accepted')
    // The first session already starts in the invited organization.
    const sessions = await useDb().select().from(hbSchema.session).where(eq(hbSchema.session.userId, user!.id))
    expect(sessions).toHaveLength(1)
    expect(sessions[0]!.activeOrganizationId).toBe(ORG)
    expect(res.headers.getSetCookie().join(';')).toContain('better-auth.session_token')

    // The link is spent: it creates no second account, for this address or another.
    expect((await signUp({ email: 'new.hire@factory.test', invitationToken: token })).status).toBeGreaterThanOrEqual(400)
    const again = await signUp({ email: 'second@factory.test', invitationToken: token })
    expect(again.status).toBe(403)
    expect(await userByEmail('second@factory.test')).toBeUndefined()
  })

  it('never takes a role from the request, and gives an invited directory address only what the invitation names', async () => {
    const { token } = await invite('role.grab@factory.test')
    const grab = await signUp({ email: 'role.grab@factory.test', invitationToken: token, role: 'system_admin' })
    expect(grab.status).toBeGreaterThanOrEqual(400)
    expect(await userByEmail('role.grab@factory.test')).toBeUndefined()

    const directoryUser = getPlantUsers().find(u => u.primaryRole && u.primaryRole !== 'user' && u.securityGroupIds?.length)
    expect(directoryUser, 'the plant dataset names a directory user with a role').toBeTruthy()
    const email = directoryUser!.email.toLowerCase()
    const invited = await invite(email)
    expect((await signUp({ email, invitationToken: invited.token })).status).toBe(200)
    const user = await userByEmail(email)
    expect(user?.role).toBe('user')
    const members = await useDb().select().from(hbSchema.member).where(eq(hbSchema.member.userId, user!.id))
    expect(members.map(m => m.organizationId)).toEqual([ORG])
  })

  it('a new link replaces the old one; a second invitation withdraws the first; lists never carry tokens', async () => {
    const first = await invite('relink@factory.test')
    const reissued = await reissueInvitation(first.invitation.id)
    expect(reissued?.token).not.toBe(first.token)
    expect(await findInvitationByToken(first.token)).toBeNull()
    expect((await findInvitationByToken(reissued!.token))?.id).toBe(first.invitation.id)
    expect((await signUp({ email: 'relink@factory.test', invitationToken: first.token })).status).toBe(403)

    const second = await invite('relink@factory.test')
    expect((await findInvitation(first.invitation.id))?.status).toBe('canceled')
    expect(await reissueInvitation(first.invitation.id)).toBeNull()

    const listed = await listInvitations(ORG)
    const row = listed.find(i => i.id === second.invitation.id)
    expect(row).toMatchObject({ email: 'relink@factory.test', status: 'pending', userRole: 'user', inviterName: 'Inviter', hasLink: true })
    expect(JSON.stringify(listed)).not.toContain(second.token)
    expect(JSON.stringify(listed)).not.toContain(hashInvitationToken(second.token))
  })

  it('keeps server-side seeding working in development builds (dev administrator, seeded users)', async () => {
    const seeded = await auth.api.signUpEmail({ body: { email: 'seeded@factory.test', password: 'Password-123456', name: 'Seeded' } })
    expect(seeded.user.email).toBe('seeded@factory.test')
  })

  it('opens only the invitation lookup to signed-out callers', () => {
    expect(isPublicApiPath('/api/invitations/some-token')).toBe(true)
    expect(isPublicApiPath('/api/organizations/org-a/invitations')).toBe(false)
  })
})
