import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { POLICY_ROLES, roleSatisfies } from '~~/shared/roles'
import { MASTER_SYSTEM_USER_PROFILES } from '~~/server/utils/authProfiles'

// ---------------------------------------------------------------------------------------------
// Test doubles: Better-Auth session lookup and the Drizzle query builder
// ---------------------------------------------------------------------------------------------
const state = vi.hoisted(() => ({
  betterAuthUser: null as any,
  dbRows: [] as any[],
  dbCalls: 0,
  dbFails: false
}))

vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.betterAuthUser ? { user: state.betterAuthUser } : null)) } }
}))

vi.mock('~~/server/utils/db', () => {
  // Every builder method returns the same thenable, which resolves to the rows of the current test.
  const chain: any = new Proxy(function () {}, {
    get(_target, prop) {
      if (prop === 'then') {
        return (resolve: (v: any) => void, reject: (e: any) => void) =>
          state.dbFails ? reject(new Error('database offline')) : resolve(state.dbRows)
      }
      return () => chain
    }
  })
  return { useDb: () => { state.dbCalls++; return chain } }
})

import { getAuthenticatedUser } from '~~/server/utils/authHelper'
import { requireUser, requirePolicy } from '~~/server/utils/authz'
import { evaluateAdminAction } from '~~/server/utils/adminGuard'
import { pickDefaultOrganization, evictBackendSessionCache } from '~~/server/utils/sessionSync'
import usersHandler from '~~/server/api/users.get'
import organizationsHandler from '~~/server/api/organizations.get'
import membersHandler from '~~/server/api/organizations/[id]/members.get'
import mappingsListHandler from '~~/server/api/security-groups/mappings/index.get'
import mappingsCreateHandler from '~~/server/api/security-groups/mappings/index.post'
import mappingsUpdateHandler from '~~/server/api/security-groups/mappings/[id].put'
import mappingsDeleteHandler from '~~/server/api/security-groups/mappings/[id].delete'
import evaluateHandler from '~~/server/api/security-groups/evaluate.post'
import syncOrgsHandler from '~~/server/api/security-groups/sync-orgs.post'
import apiKeysListHandler from '~~/server/api/security-groups/api-keys/index.get'
import apiKeysCreateHandler from '~~/server/api/security-groups/api-keys/index.post'
import apiKeysDeleteHandler from '~~/server/api/security-groups/api-keys/[id].delete'
import apiKeysTestHandler from '~~/server/api/security-groups/api-keys/test.post'

const ORIGINAL_ENV = { ...process.env }

/** Minimal h3 event: only headers (cookies) and route params are read before the guards decide. */
function event(options: { cookie?: string; authorization?: string; params?: Record<string, string> } = {}) {
  const headers: Record<string, string> = {}
  if (options.cookie) headers.cookie = options.cookie
  if (options.authorization) headers.authorization = options.authorization
  return {
    context: { params: options.params || {} },
    headers: new Headers(headers),
    node: { req: { headers, method: 'GET' }, res: {} },
    path: '/'
  } as any
}

const sessionCookie = (token: string) => `better-auth.session_token=${token}`

function signedInAs(role: string | null, id = 'u-1') {
  state.betterAuthUser = { id, name: 'Test User', email: `${id}@factory.test`, role }
  return event({ cookie: sessionCookie('real-token.signature') })
}

/** No opt-in dev mode: anonymous callers must not become the synthetic administrator. */
function outsideExplicitDevMode() {
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.NODE_ENV = 'development'
}

beforeEach(() => {
  state.betterAuthUser = null
  state.dbRows = []
  state.dbCalls = 0
  state.dbFails = false
  outsideExplicitDevMode()
})

afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

// ---------------------------------------------------------------------------------------------
describe('getAuthenticatedUser: who counts as signed in', () => {
  it('rejects anonymous callers outside explicit dev mode', async () => {
    await expect(getAuthenticatedUser(event(), true)).rejects.toMatchObject({ statusCode: 401 })
    expect(await getAuthenticatedUser(event(), false)).toBeUndefined()
  })

  it('uses the Better-Auth session when there is one', async () => {
    const user = await getAuthenticatedUser(signedInAs('technician'), true)
    expect(user).toMatchObject({ id: 'u-1', role: 'technician' })
    expect(state.dbCalls).toBe(0)
  })

  it('never resolves a bare, unsigned session token from the database (the old SSO-simulation path)', async () => {
    // The simulation used to set an unsigned `sso_...` cookie that authHelper looked up directly.
    // It now issues signed Better-Auth sessions, so only Better-Auth's own check counts.
    state.dbRows = [{ id: 'usr-admin-primary', name: 'Admin', email: 'admin@heimdall.dev', role: 'system_admin', banned: null, expiresAt: new Date(Date.now() + 60_000) }]
    for (const token of ['sso_0123456789abcdef', 'some-other-bare-token']) {
      await expect(getAuthenticatedUser(event({ cookie: sessionCookie(token) }), true)).rejects.toMatchObject({ statusCode: 401 })
    }
    expect(state.dbCalls).toBe(0)
  })

  it('gives the explicit-dev-mode fallback the seeded system_admin identity', async () => {
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    expect(await getAuthenticatedUser(event(), true)).toMatchObject({ id: 'usr-admin-primary', email: 'admin@heimdall.dev', role: 'system_admin' })
  })
})

describe('requireUser / requirePolicy', () => {
  it('maps a missing role to the least-privileged role', async () => {
    expect((await requireUser(signedInAs(null))).role).toBe('user')
  })

  /** The backend's AdminRoleDelegation setting, as GET /api/v1/systemsettings/admin-role-delegation answers. */
  function delegationSetting(heimdallAdminIsPseudoItAdmin: boolean) {
    const fetchMock = vi.fn(async (_url: string, _init?: RequestInit) =>
      new Response(JSON.stringify({ heimdallAdminIsPseudoItAdmin, allowEngineeringAdminUserCreation: false }), { status: 200 }))
    vi.stubGlobal('fetch', fetchMock)
    return fetchMock
  }

  it('checks the session role against the backend policy role sets', async () => {
    delegationSetting(false)
    for (const role of ['system_admin', 'it_admin', 'it_site_admin']) {
      expect((await requirePolicy(signedInAs(role), 'ItAdministration')).role).toBe(role)
    }
    // "admin" in the name does not make an IT administrator, and neither does a client claim.
    for (const role of ['heimdall_admin', 'admin', 'engineering_admin', 'plant_director', 'technician', 'user', 'team_lead']) {
      await expect(requirePolicy(signedInAs(role), 'ItAdministration'), role).rejects.toMatchObject({ statusCode: 403 })
    }
    await expect(requirePolicy(event(), 'ItAdministration')).rejects.toMatchObject({ statusCode: 401 })
  })

  it('lets a system_admin pass every policy, exactly like the backend', async () => {
    for (const policy of Object.keys(POLICY_ROLES) as Array<keyof typeof POLICY_ROLES>) {
      expect(roleSatisfies('system_admin', policy), policy).toBe(true)
      expect((await requirePolicy(signedInAs('system_admin'), policy)).role, policy).toBe('system_admin')
    }
  })

  it('lets the bootstrap system_admin (as signed in through the SSO simulation) pass every policy', async () => {
    // Regression: the bootstrap account was stored as the legacy `admin` role, which the BFF (like
    // the backend) refuses for ItAdministration - the admin got 403 on the Security Groups page.
    for (const policy of Object.keys(POLICY_ROLES) as Array<keyof typeof POLICY_ROLES>) {
      const caller = await requirePolicy(signedInAs('system_admin', 'usr-admin-primary'), policy)
      expect(caller).toMatchObject({ id: 'usr-admin-primary', role: 'system_admin' })
    }
    vi.stubGlobal('$fetch', vi.fn(async () => []))
    expect(Array.isArray(await mappingsListHandler(signedInAs('system_admin', 'usr-admin-primary')))).toBe(true)
    expect(Array.isArray(await apiKeysListHandler(signedInAs('system_admin', 'usr-admin-primary')))).toBe(true)
  })

  it('honours the pseudo-IT-admin delegation for heimdall_admin / admin, like the backend claims transformer', async () => {
    const fetchMock = delegationSetting(true)
    for (const role of ['heimdall_admin', 'admin']) {
      expect((await requirePolicy(signedInAs(role), 'ItAdministration')).role, role).toBe(role)
    }
    // The setting is read as the caller, never anonymously.
    const [url, init] = fetchMock.mock.calls[0]!
    expect(url).toContain('/api/v1/systemsettings/admin-role-delegation/effective')
    expect((init!.headers as Record<string, string>).Authorization).toBe('Bearer real-token')
    // Only the delegable roles: the setting never lifts anyone else.
    fetchMock.mockClear()
    for (const role of ['engineering_admin', 'plant_director', 'technician']) {
      await expect(requirePolicy(signedInAs(role), 'ItAdministration'), role).rejects.toMatchObject({ statusCode: 403 })
    }
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('fails closed when the delegation setting cannot be read', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => { throw new Error('ECONNREFUSED') }))
    await expect(requirePolicy(signedInAs('heimdall_admin'), 'ItAdministration')).rejects.toMatchObject({ statusCode: 403 })
    vi.stubGlobal('fetch', vi.fn(async () => new Response('forbidden', { status: 403 })))
    await expect(requirePolicy(signedInAs('heimdall_admin'), 'ItAdministration')).rejects.toMatchObject({ statusCode: 403 })
  })

  it('agrees with the backend that the legacy `admin` role is not an IT administrator', async () => {
    delegationSetting(false)
    expect(POLICY_ROLES.ItAdministration).not.toContain('admin')
    expect(POLICY_ROLES.SystemAdministration).toContain('admin')
    await expect(requirePolicy(signedInAs('admin'), 'ItAdministration')).rejects.toMatchObject({ statusCode: 403 })
    expect((await requirePolicy(signedInAs('admin'), 'SystemAdministration')).role).toBe('admin')
  })
})

describe('bootstrap administrator role', () => {
  it('is system_admin in the boot plugin and the master profile catalogue', () => {
    const read = (relative: string) => fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web', relative), 'utf-8')
    const plugin = read('server/dev/plugins/ensureAdminUser.ts')

    expect(plugin).toContain("const adminRole = 'system_admin'")
    // No code path may write the legacy role onto the bootstrap account any more.
    expect(plugin).not.toMatch(/role:\s*"admin"\s*\}\)\s*\n\s*\.where\(eq\(user\.id/)
    // The anonymous dev seed route (4 organisations, 89 users with a known password) is gone.
    expect(fs.existsSync(path.resolve(__dirname, '../../../src/frontend/web/server/dev/handlers/seed-admin.get.ts'))).toBe(false)
    expect(MASTER_SYSTEM_USER_PROFILES.find(p => p.id === 'usr-admin-primary')).toMatchObject({ email: 'admin@heimdall.dev', role: 'system_admin' })
    // Automation keys carry scopes, never a user: no system-administrator automation bot profiles.
    expect(MASTER_SYSTEM_USER_PROFILES.some(p => /automation/i.test(p.id) || /automation/i.test(p.name))).toBe(false)
  })
})

describe('dev profile catalogue', () => {
  it('has unique ids, e-mails and usernames (auth.user would silently skip a duplicate)', () => {
    const unique = (values: string[]) => values.filter((v, i) => values.indexOf(v) !== i)
    expect(unique(MASTER_SYSTEM_USER_PROFILES.map(p => p.id))).toEqual([])
    expect(unique(MASTER_SYSTEM_USER_PROFILES.map(p => p.email.toLowerCase()))).toEqual([])
    expect(unique(MASTER_SYSTEM_USER_PROFILES.filter(p => p.username).map(p => p.username!.toLowerCase()))).toEqual([])
  })

  it('names the administrator identities exactly as the seed does', () => {
    const seed = fs.readFileSync(path.resolve(__dirname, '../../../seed_data/seed_pipeline.py'), 'utf-8')
    const seedRow = (id: string) => {
      const row = new RegExp(`\\("${id}", "([^"]+)", "([^"]+)", "([^"]+)"`).exec(seed)
      return row ? { name: row[1], email: row[2], role: row[3] } : null
    }
    expect(seed).toMatch(/ADMIN_USER = \{\s*"id": "usr-admin-primary",\s*"name": "System Administrator",\s*"email": "admin@heimdall.dev",/)
    expect(MASTER_SYSTEM_USER_PROFILES.find(p => p.id === 'usr-admin-primary')).toMatchObject({ email: 'admin@heimdall.dev', username: 'admin', role: 'system_admin' })
    for (const id of ['usr-admin', 'dev-admin-id']) {
      const fromSeed = seedRow(id)
      expect(fromSeed, id).not.toBeNull()
      expect(MASTER_SYSTEM_USER_PROFILES.find(p => p.id === id), id).toMatchObject(fromSeed!)
    }
    expect(MASTER_SYSTEM_USER_PROFILES.find(p => p.id === 'dev-admin-id')?.email).toBe('admin-dev@heimdall.local')
  })
})

describe('identity BFF routes are no longer anonymous', () => {
  const guarded: Array<[string, (e: any) => any]> = [
    ['GET /api/users', usersHandler],
    ['GET /api/organizations', organizationsHandler],
    ['GET /api/organizations/:id/members', membersHandler],
    ['GET /api/security-groups/mappings', mappingsListHandler],
    ['POST /api/security-groups/mappings', mappingsCreateHandler],
    ['PUT /api/security-groups/mappings/:id', mappingsUpdateHandler],
    ['DELETE /api/security-groups/mappings/:id', mappingsDeleteHandler],
    ['POST /api/security-groups/evaluate', evaluateHandler],
    ['POST /api/security-groups/sync-orgs', syncOrgsHandler],
    ['GET /api/security-groups/api-keys', apiKeysListHandler],
    ['POST /api/security-groups/api-keys', apiKeysCreateHandler],
    ['DELETE /api/security-groups/api-keys/:id', apiKeysDeleteHandler],
    ['POST /api/security-groups/api-keys/test', apiKeysTestHandler]
  ]

  it.each(guarded)('%s answers 401 without a session', async (_name, handler) => {
    await expect(Promise.resolve().then(() => handler(event({ params: { id: 'org-a' } })))).rejects.toMatchObject({ statusCode: 401 })
  })

  it.each(guarded.slice(3))('%s answers 403 to a signed-in user who is not an IT administrator', async (_name, handler) => {
    for (const role of ['technician', 'engineering_admin', 'heimdall_admin']) {
      await expect(Promise.resolve().then(() => handler(signedInAs(role))), role).rejects.toMatchObject({ statusCode: 403 })
    }
  })

  it('lets IT administrators read mappings and API keys from the backend, as themselves', async () => {
    const fetchMock = vi.fn(async () => [])
    vi.stubGlobal('$fetch', fetchMock)
    expect(Array.isArray(await mappingsListHandler(signedInAs('it_admin')))).toBe(true)
    expect(Array.isArray(await apiKeysListHandler(signedInAs('system_admin')))).toBe(true)
    expect(fetchMock.mock.calls.map(c => String((c as unknown[])[0]))).toEqual([
      expect.stringMatching(/\/api\/v1\/SecurityGroupMapping$/),
      expect.stringMatching(/\/api\/v1\/automation-api-keys$/)
    ])
    for (const call of fetchMock.mock.calls) expect(((call as unknown[])[1] as any).headers.Authorization).toBe('Bearer real-token')
  })

  it('serves the whole user directory, with organizations and permissions, to every signed-in user', async () => {
    // The same rows answer both queries (users and memberships): both memberships belong to u-1.
    state.dbRows = [
      { id: 'u-1', name: 'A', email: 'a@x', role: 'technician', username: 'a', banned: null, permissions: 'organizations.manage', createdAt: new Date(), userId: 'u-1', organizationId: 'org-b', organizationName: 'Line B', memberRole: 'member' },
      { id: 'u-2', name: 'B', email: 'b@x', role: 'engineer', username: 'b', banned: true, permissions: null, createdAt: new Date(), userId: 'u-1', organizationId: 'org-a', organizationName: 'Line A', memberRole: 'owner' }
    ]
    // Owner decision: the directory is global - administrators and everyone else alike, including a
    // caller who shares no organization with anybody.
    for (const role of ['system_admin', 'heimdall_admin', 'it_admin', 'engineering_admin', 'technician', 'operator', 'shift_leader', 'user']) {
      const res = await usersHandler(signedInAs(role, 'u-outsider'))
      expect(res.users.map((u: any) => u.id), role).toEqual(['u-1', 'u-2'])
      expect(res.users[0]).toMatchObject({ banned: false, organizationCount: 2, permissions: ['organizations.manage'] })
      expect(res.users[0].organizations.map((o: any) => o.name)).toEqual(['Line A', 'Line B'])
      expect(res.users[1]).toMatchObject({ banned: true, organizationCount: 0, organizations: [], permissions: [] })
    }
  })

  it('answers 503 instead of a made-up directory when the database is unreachable', async () => {
    state.dbFails = true
    await expect(usersHandler(signedInAs('system_admin'))).rejects.toMatchObject({ statusCode: 503 })
    await expect(organizationsHandler(signedInAs('system_admin'))).rejects.toMatchObject({ statusCode: 503 })
    await expect(membersHandler({ ...signedInAs('system_admin'), context: { params: { id: 'org-a' } } })).rejects.toMatchObject({ statusCode: 503 })
  })

  it('shows an organization roster only to its members and to platform administrators', async () => {
    const roster = [{ id: 'm1', role: 'member', createdAt: new Date(), userId: 'u-member', name: 'M', email: 'm@x', username: 'm' }]
    const forOrg = (e: any) => ({ ...e, context: { params: { id: 'org-a' } } })

    state.dbRows = roster
    await expect(membersHandler(forOrg(signedInAs('technician', 'u-outsider')))).rejects.toMatchObject({ statusCode: 403 })
    // An administrator of another kind is still an outsider to this tenant.
    await expect(membersHandler(forOrg(signedInAs('engineering_admin', 'u-outsider')))).rejects.toMatchObject({ statusCode: 403 })

    expect((await membersHandler(forOrg(signedInAs('technician', 'u-member')))).members).toHaveLength(1)
    for (const role of ['system_admin', 'heimdall_admin', 'admin', 'plant_director']) {
      expect((await membersHandler(forOrg(signedInAs(role, 'u-outsider')))).members, role).toHaveLength(1)
    }
  })

  it('returns no organizations to a user without memberships instead of every tenant', async () => {
    state.dbRows = []
    expect(await organizationsHandler(signedInAs('technician'))).toEqual({ success: true, canCreate: false, organizations: [] })
    expect(await organizationsHandler(signedInAs('group_leader'))).toEqual({ success: true, canCreate: true, organizations: [] })
  })
})

describe('evaluateAdminAction: user administrators cannot escalate', () => {
  const act = (overrides: Partial<Parameters<typeof evaluateAdminAction>[0]>) =>
    evaluateAdminAction({ path: '/admin/set-role', actorId: 'actor', actorRole: 'engineering_admin', ...overrides })

  it('refuses changing your own role, even downwards', () => {
    expect(act({ targetId: 'actor', targetRole: 'engineering_admin', requestedRole: 'system_admin' })).toMatch(/own role/)
    expect(act({ actorRole: 'system_admin', targetId: 'actor', targetRole: 'system_admin', requestedRole: 'technician' })).toMatch(/own role/)
  })

  it('refuses granting a role above the caller’s own rank', () => {
    expect(act({ targetId: 'other', targetRole: 'technician', requestedRole: 'system_admin' })).toMatch(/may not grant/)
    expect(act({ targetId: 'other', targetRole: 'technician', requestedRole: 'heimdall_admin' })).toMatch(/may not grant/)
    expect(act({ actorRole: 'heimdall_admin', targetId: 'other', targetRole: 'technician', requestedRole: 'system_admin' })).toMatch(/may not grant/)
    expect(act({ path: '/admin/create-user', requestedRole: 'system_admin' })).toMatch(/may not grant/)
  })

  it('refuses acting on a more privileged user (role, password, ban, sessions, impersonation)', () => {
    for (const path of ['/admin/set-user-password', '/admin/ban-user', '/admin/remove-user', '/admin/list-user-sessions', '/admin/revoke-user-sessions', '/admin/revoke-user-session', '/admin/impersonate-user']) {
      expect(act({ path, targetId: 'root', targetRole: 'system_admin' }), path).toMatch(/below your own privilege/)
    }
    expect(act({ targetId: 'root', targetRole: 'system_admin', requestedRole: 'technician' })).toMatch(/below your own privilege/)
  })

  it('refuses lateral grants and acting on peers, except for system / Heimdall administrators', () => {
    // engineering_admin (rank 1) granting rank-1 roles: it_admin, engineering_admin, plant_engineering_manager
    for (const requestedRole of ['it_admin', 'it_site_admin', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager']) {
      expect(act({ targetId: 'other', targetRole: 'technician', requestedRole }), requestedRole).toMatch(/may not grant/)
    }
    expect(act({ path: '/admin/create-user', requestedRole: 'it_admin' })).toMatch(/may not grant/)
    // ... and administering a peer (e.g. demoting or suspending the IT administrator)
    expect(act({ targetId: 'it', targetRole: 'it_admin', requestedRole: 'technician' })).toMatch(/below your own privilege/)
    expect(act({ path: '/admin/ban-user', targetId: 'eng2', targetRole: 'engineering_admin' })).toMatch(/below your own privilege/)
    // legacy `admin` (rank 2) is not a peer granter
    expect(act({ actorRole: 'admin', targetId: 'other', targetRole: 'user', requestedRole: 'plant_director' })).toMatch(/may not grant/)
    expect(act({ actorRole: 'admin', targetId: 'other', targetRole: 'user', requestedRole: 'it_admin' })).toBeNull()
    // system / Heimdall administrators may act at their own rank
    expect(act({ actorRole: 'heimdall_admin', targetId: 'other', targetRole: 'user', requestedRole: 'heimdall_admin' })).toBeNull()
    expect(act({ actorRole: 'system_admin', targetId: 'other', targetRole: 'user', requestedRole: 'system_admin' })).toBeNull()
  })

  it('refuses unknown, empty and multiple roles', () => {
    for (const requestedRole of ['team_lead', 'generic', 'owner', '', ['admin', 'user'], 'admin,user']) {
      expect(act({ actorRole: 'system_admin', targetId: 'other', targetRole: 'user', requestedRole }), String(requestedRole)).toMatch(/exactly one known/)
    }
  })

  it('allows ordinary user administration below the caller’s rank', () => {
    expect(act({ targetId: 'other', targetRole: 'technician', requestedRole: 'group_leader' })).toBeNull()
    expect(act({ targetId: 'other', targetRole: 'user', requestedRole: 'lead_engineer' })).toBeNull()
    expect(act({ path: '/admin/ban-user', targetId: 'other', targetRole: 'engineer' })).toBeNull()
    expect(act({ actorRole: 'heimdall_admin', targetId: 'other', targetRole: 'admin', requestedRole: 'plant_director' })).toBeNull()
    expect(act({ actorRole: 'system_admin', targetId: 'other', targetRole: 'system_admin', requestedRole: 'system_admin' })).toBeNull()
    expect(act({ path: '/admin/list-users' })).toBeNull()
  })
})

describe('session synchronisation helpers', () => {
  it('starts a session in the organization where the user has the highest role, then the oldest', () => {
    expect(pickDefaultOrganization([])).toBeUndefined()
    expect(pickDefaultOrganization([
      { organizationId: 'org-b', role: 'member', createdAt: '2026-01-01' },
      { organizationId: 'org-c', role: 'admin', createdAt: '2026-03-01' },
      { organizationId: 'org-a', role: 'owner', createdAt: '2026-06-01' }
    ])).toBe('org-a')
    expect(pickDefaultOrganization([
      { organizationId: 'org-z', role: 'member', createdAt: '2026-01-01' },
      { organizationId: 'org-y', role: 'member', createdAt: '2025-01-01' }
    ])).toBe('org-y')
    expect(pickDefaultOrganization([
      { organizationId: 'org-b', role: 'member' },
      { organizationId: 'org-a', role: 'member' }
    ])).toBe('org-a')
  })

  it('evicts each affected session from the backend cache using that session’s own token', async () => {
    const fetchMock = vi.fn(async () => new Response(null, { status: 204 }))
    vi.stubGlobal('fetch', fetchMock)
    process.env.BACKEND_API_URL = 'http://backend:5099/'

    await evictBackendSessionCache(['tok-1', 'tok-1', null, '', 'tok-2'])

    expect(fetchMock).toHaveBeenCalledTimes(2)
    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit]
    expect(url).toBe('http://backend:5099/api/v1/auth/session/evict')
    expect(init.method).toBe('POST')
    expect((init.headers as Record<string, string>).Authorization).toBe('Bearer tok-1')
  })

  it('never fails the caller when the backend is unreachable', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => { throw new Error('ECONNREFUSED') }))
    await expect(evictBackendSessionCache(['tok-1'])).resolves.toBeUndefined()
  })
})
