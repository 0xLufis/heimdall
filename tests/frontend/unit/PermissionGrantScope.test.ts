// @vitest-environment node
import { beforeAll, describe, expect, it, vi } from 'vitest'

/**
 * Security review r10 E4: PUT /api/users/:id/permissions let any holder of the OrganizationManagement role (a rank-0
 * group_leader or manager) grant or revoke `organizations.manage` for a user of any organisation. Grants are now
 * limited to permissions the grantor holds and, below the organisation administrators, to users of the grantor's
 * own organisations. Real route, in-memory test database; the session lookup is stood in for.
 */
const state = vi.hoisted(() => ({ caller: null as any }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => (state.caller ? { user: state.caller, session: { token: 't' } } : null)) } }
}))

import { eq } from 'drizzle-orm'
import setPermissions from '~~/server/api/users/[id]/permissions.put'
import { useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import { openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'

function put(callerId: string, role: string, targetId: string, body: unknown) {
  state.caller = { id: callerId, name: callerId, email: `${callerId}@factory.test`, role, permissions: null }
  const headers: Record<string, string> = { 'content-type': 'application/json', cookie: 'better-auth.session_token=t.sig' }
  const event = {
    method: 'PUT',
    context: { params: { id: targetId } },
    headers: new Headers(headers),
    node: { req: { headers, method: 'PUT', body }, res: {} },
    path: `/api/users/${targetId}/permissions`
  } as any
  return Promise.resolve().then(() => setPermissions(event))
}

const permissionsOf = async (id: string) =>
  (await useDb().select({ p: hbSchema.user.permissions }).from(hbSchema.user).where(eq(hbSchema.user.id, id)))[0]?.p ?? null

beforeAll(async () => {
  await openTestDatabase()
  const db = useDb()
  await db.insert(hbSchema.user).values([
    { id: 'pg-leader-a', name: 'Leader A', email: 'pg-leader-a@factory.test', role: 'group_leader' },
    { id: 'pg-tech-a', name: 'Tech A', email: 'pg-tech-a@factory.test', role: 'technician' },
    { id: 'pg-tech-b', name: 'Tech B', email: 'pg-tech-b@factory.test', role: 'technician', permissions: 'organizations.manage' },
    { id: 'pg-platform', name: 'Platform', email: 'pg-platform@factory.test', role: 'heimdall_admin' }
  ])
  await db.insert(hbSchema.organization).values([
    { id: 'pg-org-a', name: 'A', slug: 'pg-a', createdAt: new Date() },
    { id: 'pg-org-b', name: 'B', slug: 'pg-b', createdAt: new Date() }
  ])
  await db.insert(hbSchema.member).values([
    { id: 'pg-m1', organizationId: 'pg-org-a', userId: 'pg-leader-a', role: 'member', createdAt: new Date() },
    { id: 'pg-m2', organizationId: 'pg-org-a', userId: 'pg-tech-a', role: 'member', createdAt: new Date() },
    { id: 'pg-m3', organizationId: 'pg-org-b', userId: 'pg-tech-b', role: 'member', createdAt: new Date() }
  ])
}, TEST_DATABASE_STARTUP_TIMEOUT_MS)

describe('permission grants (security review r10 E4)', () => {
  it('refuses a group leader granting to or revoking from another organisation\'s user', async () => {
    await expect(put('pg-leader-a', 'group_leader', 'pg-tech-b', { revoke: ['organizations.manage'] })).rejects.toMatchObject({ statusCode: 403 })
    expect(await permissionsOf('pg-tech-b')).toBe('organizations.manage')
  })

  it('lets a group leader grant within their own organisation', async () => {
    expect(await put('pg-leader-a', 'group_leader', 'pg-tech-a', { grant: ['organizations.manage'] })).toMatchObject({ success: true })
    expect(await permissionsOf('pg-tech-a')).toBe('organizations.manage')
  })

  it('lets a platform administrator grant in every organisation', async () => {
    expect(await put('pg-platform', 'heimdall_admin', 'pg-tech-b', { revoke: ['organizations.manage'] })).toMatchObject({ success: true })
    expect(await permissionsOf('pg-tech-b')).toBeNull()
  })
})
