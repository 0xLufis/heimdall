// @vitest-environment node
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { eq } from 'drizzle-orm'
import { SignJWT, exportJWK, generateKeyPair } from 'jose'
import { openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'

/**
 * A directory (single-tenant Entra ID) account's first sign-in: the role and organisation its
 * directory groups map to, through the real Better-Auth configuration of server/utils/auth.ts
 * against the in-memory test database. "Microsoft" here is a key pair of this file: the stubbed
 * `fetch` serves its public key as the tenant's JWKS, its token endpoint and the backend's mapping
 * evaluation, so Better-Auth verifies the ID tokens exactly as it verifies Entra's.
 */

const TENANT = '5f1c2d3e-0000-4000-8000-000000000001'
const CLIENT_ID = 'heimdall-test-client'
const ISSUER = `https://login.microsoftonline.com/${TENANT}/v2.0`
const MAPPING_KEY = 'hd_auto_directory_mapping_test_key'

// auth.ts reads the provider configuration when it is imported.
vi.hoisted(() => {
  process.env.AZURE_AD_CLIENT_ID = 'heimdall-test-client'
  process.env.AZURE_AD_CLIENT_SECRET = 'test-secret'
  process.env.AZURE_AD_TENANT_ID = '5f1c2d3e-0000-4000-8000-000000000001'
})

const { auth } = await import('~~/server/utils/auth')
const { useDb } = await import('~~/server/utils/db')
const hbSchema = await import('~~/server/database/drizzle/schema')
const { createInvitation } = await import('~~/server/utils/invitationStore')
const { DIRECTORY_MAPPING_KEY_ENV, directoryGroupsFromProfile, directoryProvisioningFrom } = await import('~~/server/utils/directoryRoleMapping')

const GROUP_TECH = '11111111-aaaa-4bbb-8ccc-000000000001'
const GROUP_LEAD = '11111111-aaaa-4bbb-8ccc-000000000002'
const GROUP_ROOT = '11111111-aaaa-4bbb-8ccc-000000000003'
const GROUP_OTHER = '11111111-aaaa-4bbb-8ccc-00000000ffff'
const ORG_A = 'org-directory-a'
const ORG_B = 'org-directory-b'

/** What the backend's mapping table holds in these tests. */
const MAPPINGS = [
  { groupIdentifier: GROUP_TECH, displayName: 'Maintenance technicians', mappedRole: 'technician', organizationId: ORG_A, isEnabled: true },
  { groupIdentifier: GROUP_LEAD, displayName: 'Group leaders', mappedRole: 'group_leader', organizationId: ORG_B, isEnabled: true },
  { groupIdentifier: GROUP_ROOT, displayName: 'Platform administrators', mappedRole: 'system_admin', organizationId: ORG_A, isEnabled: true }
]

let keys: Awaited<ReturnType<typeof generateKeyPair>>
let strangerKeys: Awaited<ReturnType<typeof generateKeyPair>>
let jwks: { keys: unknown[] }
/** Bodies and headers the backend's evaluation endpoint received. */
let evaluations: Array<{ groups: string[]; key: string | null }> = []
let evaluationStatus = 200
/** ID token the stubbed token endpoint hands out for the next authorization code. */
let tokenForCode: string | null = null

beforeAll(async () => {
  await openTestDatabase()
  keys = await generateKeyPair('RS256')
  strangerKeys = await generateKeyPair('RS256')
  jwks = { keys: [{ ...(await exportJWK(keys.publicKey)), kid: 'tenant-key', alg: 'RS256', use: 'sig' }] }
  const db = useDb()
  await db.insert(hbSchema.organization).values([
    { id: ORG_A, name: 'Press Shop', slug: 'directory-press-shop', createdAt: new Date() },
    { id: ORG_B, name: 'Body Shop', slug: 'directory-body-shop', createdAt: new Date() }
  ])
  await db.insert(hbSchema.user).values({ id: 'usr-directory-inviter', name: 'Inviter', email: 'inviter@directory.test', emailVerified: true, role: 'heimdall_admin' })
}, TEST_DATABASE_STARTUP_TIMEOUT_MS)

beforeEach(() => {
  evaluations = []
  evaluationStatus = 200
  tokenForCode = null
  vi.stubEnv(DIRECTORY_MAPPING_KEY_ENV, MAPPING_KEY)
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input instanceof Request ? input.url : input)
    if (url.includes('/discovery/v2.0/keys')) return Response.json(jwks)
    if (url.endsWith('/oauth2/v2.0/token')) return Response.json({ access_token: 'access-token', token_type: 'Bearer', expires_in: 3600, id_token: tokenForCode })
    if (url.endsWith('/api/v1/automation/security-groups/evaluate')) {
      const groups = JSON.parse(String(init?.body)).groupIdentifiers as string[]
      evaluations.push({ groups, key: new Headers(init?.headers).get('x-api-key') })
      if (evaluationStatus !== 200) return new Response(null, { status: evaluationStatus })
      const lower = groups.map(g => g.toLowerCase())
      return Response.json({ inputCount: groups.length, matchedMappings: MAPPINGS.filter(m => lower.includes(m.groupIdentifier)) })
    }
    // Profile photo, session-cache eviction.
    return new Response(null, { status: 404 })
  }))
})
afterEach(() => {
  vi.unstubAllGlobals()
  vi.unstubAllEnvs()
})

const idToken = (email: string, claims: Record<string, unknown> = {}, signer = () => keys.privateKey) =>
  new SignJWT({ tid: TENANT, oid: `oid-${email}`, email, name: 'Directory User', email_verified: true, ...claims })
    .setProtectedHeader({ alg: 'RS256', kid: 'tenant-key' })
    .setIssuer(ISSUER).setAudience(CLIENT_ID).setSubject(`sub-${email}`).setIssuedAt().setExpirationTime('5m')
    .sign(signer())

/** Sign-in with an ID token the client holds (`/sign-in/social`): Better-Auth verifies it against the tenant's keys. */
const signIn = async (email: string, claims: Record<string, unknown> = {}, extraBody: Record<string, unknown> = {}, signer?: () => CryptoKey) =>
  auth.handler(new Request('http://localhost:3000/api/auth/sign-in/social', {
    method: 'POST',
    headers: { 'content-type': 'application/json', origin: 'http://localhost:3000' },
    body: JSON.stringify({ provider: 'microsoft', idToken: { token: await idToken(email, claims, signer as any) }, ...extraBody })
  }))

const userByEmail = async (email: string) => (await useDb().select().from(hbSchema.user).where(eq(hbSchema.user.email, email)))[0]
const membershipsOf = async (userId: string) => (await useDb().select().from(hbSchema.member).where(eq(hbSchema.member.userId, userId)))
  .map(m => `${m.organizationId}:${m.role}`).sort()
const sessionsOf = (userId: string) => useDb().select().from(hbSchema.session).where(eq(hbSchema.session.userId, userId))

describe('what a token and the mappings give', () => {
  it('reads groups only from the `groups` claim of a token of the configured tenant', () => {
    expect(directoryGroupsFromProfile({ tid: TENANT, groups: [GROUP_TECH, ` ${GROUP_LEAD} `, GROUP_TECH, 7, '', null] }, TENANT)).toEqual([GROUP_TECH, GROUP_LEAD])
    expect(directoryGroupsFromProfile({ tid: 'another-tenant', groups: [GROUP_ROOT] }, TENANT)).toEqual([])
    expect(directoryGroupsFromProfile({ groups: [GROUP_ROOT] }, TENANT)).toEqual([])
    expect(directoryGroupsFromProfile({ tid: TENANT, groups: [GROUP_ROOT] }, undefined)).toEqual([])
    // Other claims and shapes name no groups.
    expect(directoryGroupsFromProfile({ tid: TENANT, roles: ['system_admin'], wids: [GROUP_ROOT], role: 'system_admin' }, TENANT)).toEqual([])
    expect(directoryGroupsFromProfile({ tid: TENANT, groups: GROUP_ROOT }, TENANT)).toEqual([])
    expect(directoryGroupsFromProfile({ tid: TENANT, _claim_names: { groups: 'src1' } }, TENANT)).toEqual([])
    expect(directoryGroupsFromProfile(null, TENANT)).toEqual([])
  })

  it('gives one role (the most privileged matched), member rows only, and ignores what the token did not name', () => {
    // Two organisations' mappings: neither picks the (global) role of the account; it joins both as `user`.
    expect(directoryProvisioningFrom(MAPPINGS.slice(0, 2), [GROUP_TECH.toUpperCase(), GROUP_LEAD])).toEqual({
      role: null, organizationIds: [ORG_A, ORG_B], matchedGroups: ['Maintenance technicians', 'Group leaders']
    })
    // One organisation's mappings: the most privileged of them.
    expect(directoryProvisioningFrom([MAPPINGS[0]!, { ...MAPPINGS[1]!, organizationId: ORG_A }], [GROUP_TECH, GROUP_LEAD]))
      .toMatchObject({ role: 'group_leader', organizationIds: [ORG_A] })
    // A mapping without an organisation (platform administrators only) gives its role whatever the others say.
    expect(directoryProvisioningFrom([MAPPINGS[0]!, { ...MAPPINGS[1]!, organizationId: null }, { ...MAPPINGS[1]!, groupIdentifier: GROUP_OTHER, organizationId: ORG_B }], [GROUP_TECH, GROUP_LEAD, GROUP_OTHER]))
      .toMatchObject({ role: 'group_leader', organizationIds: [ORG_A, ORG_B] })
    // A mapping of a group the token does not carry is not applied, whatever the backend answered.
    expect(directoryProvisioningFrom(MAPPINGS, [GROUP_TECH])).toMatchObject({ role: 'technician', organizationIds: [ORG_A] })
    // Disabled, unknown-role and `user` mappings add no role.
    expect(directoryProvisioningFrom([{ ...MAPPINGS[1]!, isEnabled: false }], [GROUP_LEAD]).role).toBeNull()
    expect(directoryProvisioningFrom([{ ...MAPPINGS[0]!, mappedRole: 'wizard' }], [GROUP_TECH]).role).toBeNull()
    expect(directoryProvisioningFrom([{ ...MAPPINGS[0]!, mappedRole: 'user' }], [GROUP_TECH])).toMatchObject({ role: null, organizationIds: [ORG_A] })
  })

  it('does not let one organisation\'s mapping choose the role for another organisation\'s people (review r9 C-1)', () => {
    const elevated = { groupIdentifier: GROUP_OTHER, displayName: 'All staff (A)', mappedRole: 'engineering_admin', organizationId: ORG_A, isEnabled: true }
    const own = { groupIdentifier: GROUP_OTHER, displayName: 'All staff (B)', mappedRole: 'user', organizationId: ORG_B, isEnabled: true }
    expect(directoryProvisioningFrom([elevated, own], [GROUP_OTHER]).role).toBeNull()
  })

  it('grants platform administration only where a mapping names it for one of the token\'s groups, without an organisation', () => {
    expect(directoryProvisioningFrom(MAPPINGS, [GROUP_TECH, GROUP_LEAD]).role).toBeNull()
    expect(directoryProvisioningFrom(MAPPINGS, [GROUP_ROOT])).toMatchObject({ role: 'system_admin', organizationIds: [] })
    expect(directoryProvisioningFrom([{ ...MAPPINGS[2]!, mappedRole: 'plant_director' }], [GROUP_ROOT])).toMatchObject({ role: 'plant_director', organizationIds: [] })
  })
})

describe('first sign-in of a directory account (server/utils/auth.ts over HTTP)', () => {
  it('creates a mapped account with the mapped role, in the mapped organisation, signed in there', async () => {
    const res = await signIn('tech@directory.test', { groups: [GROUP_TECH, GROUP_OTHER] })
    expect(res.status).toBe(200)
    const user = await userByEmail('tech@directory.test')
    expect(user?.role).toBe('technician')
    expect(await membershipsOf(user!.id)).toEqual([`${ORG_A}:member`])
    const sessions = await sessionsOf(user!.id)
    expect(sessions).toHaveLength(1)
    expect(sessions[0]!.activeOrganizationId).toBe(ORG_A)
    // The backend saw the token's groups and the configured key, nothing else.
    expect(evaluations).toEqual([{ groups: [GROUP_TECH, GROUP_OTHER], key: MAPPING_KEY }])
  })

  it('joins every mapped organisation as member; mappings of two organisations give no role (review r9 C-1)', async () => {
    expect((await signIn('lead@directory.test', { groups: [GROUP_TECH, GROUP_LEAD] })).status).toBe(200)
    const user = await userByEmail('lead@directory.test')
    expect(user?.role).toBe('user')
    expect(await membershipsOf(user!.id)).toEqual([`${ORG_A}:member`, `${ORG_B}:member`])
  })

  it('leaves an unmapped account, and one whose token names no groups, as `user` without an organisation', async () => {
    expect((await signIn('unmapped@directory.test', { groups: [GROUP_OTHER] })).status).toBe(200)
    const unmapped = await userByEmail('unmapped@directory.test')
    expect(unmapped?.role).toBe('user')
    expect(await membershipsOf(unmapped!.id)).toEqual([])

    evaluations = []
    expect((await signIn('nogroups@directory.test')).status).toBe(200)
    expect((await userByEmail('nogroups@directory.test'))?.role).toBe('user')
    expect(evaluations).toEqual([])
  })

  it('never takes a role or groups from the request', async () => {
    const res = await signIn('grab@directory.test', {}, {
      role: 'system_admin', groups: [GROUP_ROOT], user: { role: 'system_admin' }, additionalData: { role: 'system_admin', groups: [GROUP_ROOT] }
    })
    expect(res.status).toBe(200)
    expect((await userByEmail('grab@directory.test'))?.role).toBe('user')
    expect(evaluations).toEqual([])

    // Claims that are not the directory's group membership do not count either.
    expect((await signIn('claims@directory.test', { roles: ['system_admin'], role: 'system_admin', wids: [GROUP_ROOT] })).status).toBe(200)
    expect((await userByEmail('claims@directory.test'))?.role).toBe('user')
    expect(evaluations).toEqual([])
  })

  it('refuses a token the tenant did not sign, and one of another tenant, and creates nothing', async () => {
    const forged = await signIn('forged@directory.test', { groups: [GROUP_ROOT] }, {}, () => strangerKeys.privateKey)
    expect(forged.status).toBe(401)
    expect(await userByEmail('forged@directory.test')).toBeUndefined()

    // Signed by the tenant's key but naming another tenant: the provider's own claim check refuses it.
    const otherTenant = await signIn('other.tenant@directory.test', { tid: 'ffffffff-0000-4000-8000-000000000009', groups: [GROUP_ROOT] })
    expect(otherTenant.status).toBe(401)
    expect(await userByEmail('other.tenant@directory.test')).toBeUndefined()
    expect(evaluations).toEqual([])
  })

  it('creates the account as `user` when no key is configured or the backend refuses or fails', async () => {
    vi.stubEnv(DIRECTORY_MAPPING_KEY_ENV, '')
    expect((await signIn('nokey@directory.test', { groups: [GROUP_LEAD] })).status).toBe(200)
    expect((await userByEmail('nokey@directory.test'))?.role).toBe('user')
    expect(evaluations).toEqual([])

    vi.stubEnv(DIRECTORY_MAPPING_KEY_ENV, MAPPING_KEY)
    evaluationStatus = 401
    expect((await signIn('refused@directory.test', { groups: [GROUP_LEAD] })).status).toBe(200)
    const refused = await userByEmail('refused@directory.test')
    expect(refused?.role).toBe('user')
    expect(await membershipsOf(refused!.id)).toEqual([])
  })

  it('applies the mapping at creation only: a later sign-in neither promotes nor demotes', async () => {
    expect((await signIn('later@directory.test', { groups: [GROUP_TECH] })).status).toBe(200)
    const user = await userByEmail('later@directory.test')
    expect(user?.role).toBe('technician')

    // An administrator changes the role; the directory user then gains a more privileged group.
    await useDb().update(hbSchema.user).set({ role: 'operator' }).where(eq(hbSchema.user.id, user!.id))
    evaluations = []
    expect((await signIn('later@directory.test', { groups: [GROUP_TECH, GROUP_LEAD, GROUP_ROOT] })).status).toBe(200)
    expect((await userByEmail('later@directory.test'))?.role).toBe('operator')
    expect(await membershipsOf(user!.id)).toEqual([`${ORG_A}:member`])
    expect(evaluations).toEqual([])

    // An account that existed as `user` is not promoted when it first uses the directory sign-in.
    await useDb().insert(hbSchema.user).values({ id: 'usr-directory-existing', name: 'Existing', email: 'existing@directory.test', emailVerified: true, role: 'user' })
    expect((await signIn('existing@directory.test', { groups: [GROUP_LEAD] })).status).toBe(200)
    expect((await userByEmail('existing@directory.test'))?.role).toBe('user')
    expect(await membershipsOf('usr-directory-existing')).toEqual([])
  })

  it('keeps a platform-administration mapping an administrator stored for a named group', async () => {
    expect((await signIn('root@directory.test', { groups: [GROUP_ROOT] })).status).toBe(200)
    const user = await userByEmail('root@directory.test')
    expect(user?.role).toBe('system_admin')
    expect(await membershipsOf(user!.id)).toEqual([])
  })

  it('gives an invited account exactly its invitation, whatever its directory groups map to', async () => {
    // A sign-in the directory is no gate for (a multi-tenant app registration) needs the invitation.
    vi.stubEnv('AZURE_AD_TENANT_ID', 'common')
    const refused = await signIn('walkin@directory.test', { groups: [GROUP_LEAD] })
    expect(refused.status).toBeGreaterThanOrEqual(400)
    expect(await userByEmail('walkin@directory.test')).toBeUndefined()

    await createInvitation({ organizationId: ORG_B, email: 'invited@directory.test', memberRole: 'member', userRole: 'operator', inviterId: 'usr-directory-inviter' })
    evaluations = []
    expect((await signIn('invited@directory.test', { groups: [GROUP_TECH, GROUP_ROOT] })).status).toBe(200)
    const user = await userByEmail('invited@directory.test')
    expect(user?.role).toBe('operator')
    expect(await membershipsOf(user!.id)).toEqual([`${ORG_B}:member`])
    expect(evaluations).toEqual([])
  })

  it('maps the groups of the token the tenant\'s token endpoint returns for an authorization code', async () => {
    const start = await auth.handler(new Request('http://localhost:3000/api/auth/sign-in/social', {
      method: 'POST',
      headers: { 'content-type': 'application/json', origin: 'http://localhost:3000' },
      body: JSON.stringify({ provider: 'microsoft', callbackURL: '/dashboard' })
    }))
    expect(start.status).toBe(200)
    const { url } = await start.json() as { url: string }
    const authorize = new URL(url)
    expect(authorize.origin + authorize.pathname).toBe(`https://login.microsoftonline.com/${TENANT}/oauth2/v2.0/authorize`)
    const cookie = start.headers.getSetCookie().map(c => c.split(';')[0]).join('; ')

    tokenForCode = await idToken('code@directory.test', { groups: [GROUP_LEAD] })
    // A `role` in the callback query is not an input of anything.
    const callback = await auth.handler(new Request(
      `http://localhost:3000/api/auth/callback/microsoft?code=authorization-code&state=${encodeURIComponent(authorize.searchParams.get('state')!)}&role=system_admin`,
      { headers: { cookie } }
    ))
    expect(callback.status).toBe(302)
    expect(callback.headers.get('location')).toContain('/dashboard')
    const user = await userByEmail('code@directory.test')
    expect(user?.role).toBe('group_leader')
    expect(await membershipsOf(user!.id)).toEqual([`${ORG_B}:member`])
  })
})
