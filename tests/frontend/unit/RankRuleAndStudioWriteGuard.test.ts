// @vitest-environment node
import { beforeAll, describe, expect, it } from 'vitest'
// The real cookie format of the installed better-auth-studio (not re-implemented here).
import { createStudioSession, encryptSession } from '~~/node_modules/better-auth-studio/dist/utils/session.js'
import { canAdministerUser, canGrantRole, grantableRoles, HEIMDALL_ROLES } from '~~/shared/roles'
import { authorizeStudioRequest, classifyStudioRequest, decryptStudioSession, evaluateStudioWrite, loadStudioCaller } from '~~/server/utils/studioWriteGuard'
import { useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import { openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'

describe('rank rule: grants strictly below the granter (system / Heimdall admins excepted)', () => {
  it('never lets a rank-1 administrator grant a rank-1 role', () => {
    for (const actor of ['engineering_admin', 'it_admin', 'it_site_admin', 'plant_engineering_manager']) {
      for (const role of ['it_admin', 'it_site_admin', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager']) {
        expect(canGrantRole(actor, role), `${actor} -> ${role}`).toBe(false)
      }
      expect(canGrantRole(actor, 'technician')).toBe(true)
    }
  })

  it('lets system and Heimdall administrators grant at their own rank, nobody above it', () => {
    expect(canGrantRole('system_admin', 'system_admin')).toBe(true)
    expect(canGrantRole('heimdall_admin', 'heimdall_admin')).toBe(true)
    expect(canGrantRole('heimdall_admin', 'system_admin')).toBe(false)
    expect(canGrantRole('admin', 'heimdall_admin')).toBe(false)
    expect(canGrantRole('admin', 'it_admin')).toBe(true)
    expect(canGrantRole('plant_director', 'plant_director')).toBe(false)
  })

  it('applies the same rule to administering a user', () => {
    expect(canAdministerUser('engineering_admin', 'it_admin')).toBe(false)
    expect(canAdministerUser('engineering_admin', 'engineering_admin')).toBe(false)
    expect(canAdministerUser('engineering_admin', 'engineer')).toBe(true)
    expect(canAdministerUser('heimdall_admin', 'admin')).toBe(true)
    expect(canAdministerUser('heimdall_admin', 'system_admin')).toBe(false)
  })

  it('offers role pickers exactly the grantable roles', () => {
    expect(grantableRoles('system_admin')).toEqual([...HEIMDALL_ROLES])
    const engineering = grantableRoles('engineering_admin')
    expect(engineering).not.toContain('it_admin')
    expect(engineering).not.toContain('engineering_admin')
    expect(engineering).toContain('technician')
    expect(grantableRoles('technician')).toEqual([])
  })
})

describe('Identity Studio write guard', () => {
  const SECRET = 'studio-guard-test-secret-0123456789'
  const cookieFor = (id: string, role = 'system_admin') =>
    encryptSession(createStudioSession({ id, email: `${id}@factory.test`, name: id, role }), SECRET)
  const request = async (method: string, path: string, body: unknown, userId?: string) =>
    authorizeStudioRequest({ method, path, body, wantsHtml: false, caller: await loadStudioCaller(userId) })

  beforeAll(async () => {
    await openTestDatabase()
    await useDb().insert(hbSchema.user).values([
      { id: 'st-root', name: 'Root', email: 'st-root@factory.test', role: 'system_admin' },
      { id: 'st-platform', name: 'Platform', email: 'st-platform@factory.test', role: 'heimdall_admin' },
      { id: 'st-it', name: 'IT', email: 'st-it@factory.test', role: 'it_admin' },
      { id: 'st-eng', name: 'Eng', email: 'st-eng@factory.test', role: 'engineering_admin' },
      { id: 'st-tech', name: 'Tech', email: 'st-tech@factory.test', role: 'technician' }
    ])
    await useDb().insert(hbSchema.session).values({ id: 'st-root-session', token: 'st-root-token', userId: 'st-root', expiresAt: new Date(Date.now() + 60_000), updatedAt: new Date() })
  }, TEST_DATABASE_STARTUP_TIMEOUT_MS)

  it('reads the real better-auth-studio cookie and rejects forged or foreign ones', () => {
    expect(decryptStudioSession(cookieFor('st-it'), SECRET)?.userId).toBe('st-it')
    expect(decryptStudioSession(cookieFor('st-it'), 'another-secret-0123456789abcdef')).toBeNull()
    expect(decryptStudioSession('not-a-cookie', SECRET)).toBeNull()
  })

  it('stops an IT administrator from writing roles (the reported hole)', async () => {
    const promote = await request('PUT', '/api/users/st-it', { role: 'system_admin' }, 'st-it')
    expect(promote.status).toBe(403)
    expect((await request('PUT', '/api/users/st-tech', { role: 'it_admin' }, 'st-it')).status).toBe(403)
    expect((await request('POST', '/api/users', { email: 'x@y', name: 'x', role: 'system_admin' }, 'st-it')).status).toBe(403)
  })

  it('applies the admin-endpoint rules to user administrators', async () => {
    expect((await request('PUT', '/api/users/st-tech', { role: 'engineer' }, 'st-platform')).status).toBe(200)
    expect((await request('PUT', '/api/users/st-tech', { role: 'system_admin' }, 'st-platform')).status).toBe(403)
    expect((await request('PUT', '/api/users/st-platform', { role: 'technician' }, 'st-platform')).status).toBe(403)
    expect((await request('POST', '/api/admin/ban-user', { userId: 'st-root' }, 'st-platform')).status).toBe(403)
    expect((await request('DELETE', '/api/sessions/st-root-session', undefined, 'st-platform')).status).toBe(403)
    expect((await request('PUT', '/api/users/st-it', { role: 'technician' }, 'st-platform')).status).toBe(200)
    // Engineering administrators administer users only in the main app (delegation switch).
    expect((await request('PUT', '/api/users/st-tech', { role: 'engineer' }, 'st-eng')).status).toBe(403)
    expect((await request('PUT', '/api/users/st-it', { name: 'Renamed' }, 'st-eng')).status).toBe(403)
    expect((await request('PUT', '/api/users/st-platform', { role: 'heimdall_admin' }, 'st-root')).status).toBe(200)
  })

  it('reserves seeding and tools for system administrators and organisations for Heimdall administrators', async () => {
    expect((await request('POST', '/api/tools/write-env-secret', {}, 'st-platform')).status).toBe(403)
    expect((await request('POST', '/api/seed/users', {}, 'st-platform')).status).toBe(403)
    expect((await request('POST', '/api/tools/write-env-secret', {}, 'st-root')).status).toBe(200)
    expect((await request('POST', '/api/organizations', {}, 'st-platform')).status).toBe(200)
  })

  it('admits platform administrators only, reads included, with the current database role', async () => {
    expect((await request('PUT', '/api/users/st-tech', { role: 'engineer' })).status).toBe(401)
    expect((await request('GET', '/api/users', undefined)).status).toBe(401)
    expect((await request('GET', '/api/users', undefined, 'st-it')).status).toBe(403)
    expect((await request('GET', '/api/users', undefined, 'st-eng')).status).toBe(403)
    expect((await request('GET', '/api/users', undefined, 'st-platform')).status).toBe(200)
    // Studio's own sign-in is closed for everybody with one answer.
    expect((await request('POST', '/api/auth/sign-in', { email: 'a', password: 'b' })).status).toBe(404)
    expect((await request('POST', '/auth/sign-in', { email: 'a', password: 'b' }, 'st-root')).status).toBe(404)
    // Aliases Studio routes as API calls are decided as API calls.
    expect((await request('GET', '/users', undefined, 'st-it')).status).toBe(403)
  })

  it('classifies unknown writes as system-only', () => {
    expect(classifyStudioRequest('POST', '/api/something-new', {})).toEqual({ kind: 'system' })
    expect(evaluateStudioWrite({ kind: 'system' }, { id: 'a', role: 'heimdall_admin' })).toMatch(/system administrators/)
  })
})
