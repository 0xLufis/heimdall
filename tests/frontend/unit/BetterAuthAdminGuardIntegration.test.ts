// @vitest-environment node
import { describe, it, expect, beforeAll, beforeEach, vi } from 'vitest'
import { betterAuth } from 'better-auth'
import { memoryAdapter } from 'better-auth/adapters/memory'
import { admin, organization } from 'better-auth/plugins'
import { adminAc, userAc } from 'better-auth/plugins/admin/access'
import { adminCreatedUserMembership, adminEscalationGuard } from '~~/server/utils/adminGuard'
import { DEFAULT_ROLE, HEIMDALL_ROLES, USER_ADMIN_ROLES, isPlatformAdminRole } from '~~/shared/roles'

/**
 * Runs the real Better-Auth admin + organization plugins (in-memory database) with the same role
 * map, escalation guard and organization-creation rule that server/utils/auth.ts configures.
 */
const db: Record<string, any[]> = { user: [], session: [], account: [], verification: [], organization: [], member: [], invitation: [] }
const userAdminRoles: readonly string[] = USER_ADMIN_ROLES

const auth = betterAuth({
  baseURL: 'http://localhost:3000',
  secret: 'heimdall-unit-test-secret-0123456789abcdef',
  database: memoryAdapter(db),
  emailAndPassword: { enabled: true },
  hooks: { before: adminEscalationGuard, after: adminCreatedUserMembership },
  plugins: [
    admin({
      adminRoles: [...USER_ADMIN_ROLES],
      defaultRole: DEFAULT_ROLE,
      roles: Object.fromEntries(HEIMDALL_ROLES.map(role => [role, userAdminRoles.includes(role) ? adminAc : userAc]))
    }),
    organization({ allowUserToCreateOrganization: user => isPlatformAdminRole((user as any).role) })
  ]
})

const users: Record<string, { id: string; headers: Headers }> = {}

/** The backend's Admin Role Delegation setting, as adminGuard reads it (fetch is stubbed). */
const delegation = { allowEngineeringAdminUserCreation: true, heimdallAdminIsPseudoItAdmin: false }
const backendFetch = vi.fn(async (url: string | URL | Request, init?: RequestInit) => {
  expect(String(url)).toContain('/api/v1/systemsettings/admin-role-delegation')
  // Read as the caller, never anonymously.
  expect(new Headers(init?.headers).get('authorization')).toMatch(/^Bearer /)
  return new Response(JSON.stringify(delegation), { status: 200, headers: { 'content-type': 'application/json' } })
})

async function createUser(key: string, role: string) {
  const email = `${key}@factory.test`
  const password = 'Password-123456'
  const created = await auth.api.signUpEmail({ body: { email, password, name: key } })
  db.user.find(u => u.id === created.user.id).role = role
  const signedIn = await auth.api.signInEmail({ body: { email, password }, returnHeaders: true })
  const cookie = signedIn.headers.getSetCookie().map(c => c.split(';')[0]).join('; ')
  users[key] = { id: created.user.id, headers: new Headers({ cookie }) }
}

const roleOf = (key: string) => db.user.find(u => u.id === users[key]!.id).role
const setRole = (actor: string, target: string, role: string) =>
  auth.api.setRole({ headers: users[actor]!.headers, body: { userId: users[target]!.id, role: role as any } })

describe('Better-Auth admin endpoints with the Heimdall role map and escalation guard', () => {
  beforeEach(() => {
    vi.stubGlobal('fetch', backendFetch)
    delegation.allowEngineeringAdminUserCreation = true
  })

  beforeAll(async () => {
    await createUser('root', 'system_admin')
    await createUser('platform', 'heimdall_admin')
    await createUser('engadmin', 'engineering_admin')
    await createUser('tech', 'technician')
    await createUser('othertech', 'manager')
    // Organisation A: the engineering administrator and the technician; B: a manager of another tenant.
    db.organization.push({ id: 'org-a', name: 'A', slug: 'a', createdAt: new Date() }, { id: 'org-b', name: 'B', slug: 'b', createdAt: new Date() })
    for (const [key, org] of [['engadmin', 'org-a'], ['tech', 'org-a'], ['othertech', 'org-b']] as const) {
      db.member.push({ id: `m-${key}`, organizationId: org, userId: users[key]!.id, role: 'member', createdAt: new Date() })
    }
  })

  it('accepts every backend role (group_leader, plant_director, ... were rejected before)', async () => {
    for (const role of ['group_leader', 'shift_leader', 'lead_engineer', 'controls_engineer', 'operator', 'operative_planner', 'plant_director', 'it_site_admin']) {
      await setRole('root', 'tech', role)
      expect(roleOf('tech')).toBe(role)
    }
    await setRole('root', 'tech', 'technician')
  })

  it('rejects role names the backend does not know', async () => {
    for (const role of ['team_lead', 'generic']) {
      await expect(setRole('root', 'tech', role)).rejects.toMatchObject({ status: expect.stringMatching(/FORBIDDEN|BAD_REQUEST/) })
    }
    expect(roleOf('tech')).toBe('technician')
  })

  it('stops an engineering administrator from making themselves or anyone a system administrator', async () => {
    await expect(setRole('engadmin', 'engadmin', 'system_admin')).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(setRole('engadmin', 'tech', 'system_admin')).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(setRole('engadmin', 'tech', 'heimdall_admin')).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(setRole('platform', 'platform', 'system_admin')).rejects.toMatchObject({ status: 'FORBIDDEN' })
    expect(roleOf('engadmin')).toBe('engineering_admin')
    expect(roleOf('platform')).toBe('heimdall_admin')
    expect(roleOf('tech')).toBe('technician')
  })

  it('stops a lower administrator from touching a system administrator', async () => {
    const target = { userId: users.root!.id }
    await expect(setRole('engadmin', 'root', 'technician')).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(auth.api.setUserPassword({ headers: users.engadmin!.headers, body: { ...target, newPassword: 'Hijacked-123456' } })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(auth.api.banUser({ headers: users.platform!.headers, body: target })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(auth.api.listUserSessions({ headers: users.engadmin!.headers, body: target })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    expect(roleOf('root')).toBe('system_admin')
  })

  it('refuses lateral grants: an engineering administrator cannot grant it_admin or engineering_admin', async () => {
    for (const role of ['it_admin', 'engineering_admin', 'plant_engineering_manager']) {
      await expect(setRole('engadmin', 'tech', role), role).rejects.toMatchObject({ status: 'FORBIDDEN' })
    }
    expect(roleOf('tech')).toBe('technician')
    // A Heimdall administrator may grant at their own rank
    await setRole('platform', 'tech', 'plant_director')
    expect(roleOf('tech')).toBe('plant_director')
    await setRole('platform', 'tech', 'technician')
  })

  it('refuses user administration by an engineering administrator while the delegation switch is off', async () => {
    delegation.allowEngineeringAdminUserCreation = false
    await expect(setRole('engadmin', 'tech', 'engineer')).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(auth.api.createUser({ headers: users.engadmin!.headers, body: { email: 'new@factory.test', password: 'Password-123456', name: 'New', role: 'technician' as any } })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    expect(roleOf('tech')).toBe('technician')
    // Platform administrators do not depend on the switch (and do not read it)
    backendFetch.mockClear()
    await setRole('platform', 'tech', 'engineer')
    expect(backendFetch).not.toHaveBeenCalled()
    await setRole('platform', 'tech', 'technician')
  })

  it('still allows ordinary user administration', async () => {
    await setRole('engadmin', 'tech', 'engineer')
    expect(roleOf('tech')).toBe('engineer')
    await setRole('platform', 'tech', 'technician')
    expect(roleOf('tech')).toBe('technician')
  })

  it('keeps an engineering administrator to the users of their own organisations (security review r10 E2)', async () => {
    const other = { userId: users.othertech!.id }
    const as = users.engadmin!.headers
    await expect(auth.api.setUserPassword({ headers: as, body: { ...other, newPassword: 'Hijacked-123456' } })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(auth.api.banUser({ headers: as, body: other })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(auth.api.removeUser({ headers: as, body: other })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(setRole('engadmin', 'othertech', 'engineer')).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(auth.api.impersonateUser({ headers: as, body: other })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    // Impersonation is for platform administrators, also inside the own organisation.
    await expect(auth.api.impersonateUser({ headers: as, body: { userId: users.tech!.id } })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    expect(roleOf('othertech')).toBe('manager')
    // Platform administrators act on every organisation.
    await setRole('platform', 'othertech', 'engineer')
    expect(roleOf('othertech')).toBe('engineer')
    await setRole('platform', 'othertech', 'manager')
  })

  it('puts an account an engineering administrator creates into their active organisation', async () => {
    const as = users.engadmin!.headers
    const body = { email: 'created-by-eng@factory.test', password: 'Password-123456', name: 'Created', role: 'technician' as any }
    await expect(auth.api.createUser({ headers: as, body })).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await auth.api.setActiveOrganization({ headers: as, body: { organizationId: 'org-a' } })
    const created = await auth.api.createUser({ headers: as, body })
    expect(db.member.filter(m => m.userId === created.user.id).map(m => m.organizationId)).toEqual(['org-a'])
  })

  it('lets only platform administrators create organizations', async () => {
    const create = (actor: string, slug: string) =>
      auth.api.createOrganization({ headers: users[actor]!.headers, body: { name: slug, slug } })

    await expect(create('tech', 'tech-org')).rejects.toMatchObject({ status: 'FORBIDDEN' })
    await expect(create('engadmin', 'eng-org')).rejects.toMatchObject({ status: 'FORBIDDEN' })
    expect((await create('platform', 'line-99'))?.slug).toBe('line-99')
  })
})
