import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { canAdministerUser, canGrantRole, grantableRoles, hasPlantWideAccess, HEIMDALL_ROLES, isPlatformAdminRole, isUserAdminRole, roleRank, roleSatisfies, USER_ADMIN_ROLES } from '~~/shared/roles'
import { evaluateAdminAction, evaluateOrganizationPluginCall } from '~~/server/utils/adminGuard'
import { evaluateStudioWrite } from '~~/server/utils/studioWriteGuard'
import { evaluateOrganizationAction } from '~~/server/utils/organizationRules'
import studioConfig from '~~/studio.config'

/**
 * Owner decision 2026-11-16: the plant director has master read/write access to plant data in every
 * organisation but no system administration (users, roles, sessions, auth and delegation settings,
 * PKI, system settings, API keys, security group mappings, plugin signing). BFF and Better-Auth side;
 * the backend half is PlantDirectorAccessTests.cs.
 */
describe('plant director: plant data in every organisation', () => {
  const director = { id: 'director', role: 'plant_director' }

  it('is not tenant-scoped and manages every organisation without being a member', () => {
    expect(hasPlantWideAccess('plant_director')).toBe(true)
    for (const action of ['create', 'update', 'delete', 'manageMembers'] as const) {
      expect(evaluateOrganizationAction(director, action, { actorMemberRole: null }), action).toBeNull()
    }
    expect(evaluateOrganizationPluginCall('/organization/update', 'plant_director', undefined)).toBeNull()
  })

  it('holds the policies the BFF checks before plant data writes', () => {
    for (const policy of ['EndpointConfigManagement', 'ComponentManagement', 'FunctionalSettingsManagement', 'SkillsManagement', 'DelegationManagement', 'RemoteExecution', 'EscalationMatrixManagement'] as const) {
      expect(roleSatisfies('plant_director', policy), policy).toBe(true)
    }
  })
})

describe('plant director: no system administration', () => {
  const director = { id: 'director', role: 'plant_director' }

  it('is no platform, IT or user administrator', () => {
    expect(isPlatformAdminRole('plant_director')).toBe(false)
    expect(isUserAdminRole('plant_director')).toBe(false)
    expect(USER_ADMIN_ROLES as readonly string[]).not.toContain('plant_director')
    for (const policy of ['SystemAdministration', 'ItAdministration', 'PluginManagement'] as const) {
      expect(roleSatisfies('plant_director', policy), policy).toBe(false)
    }
  })

  it('grants no role and administers no user, itself included', () => {
    expect(grantableRoles('plant_director')).toEqual([])
    for (const role of HEIMDALL_ROLES) {
      expect(canGrantRole('plant_director', role), role).toBe(false)
      expect(canAdministerUser('plant_director', role), role).toBe(false)
      expect(evaluateAdminAction({ path: '/admin/set-role', actorId: 'director', actorRole: 'plant_director', targetId: 'other', targetRole: 'user', requestedRole: role }), role).toMatch(/may not grant/)
    }
    expect(evaluateAdminAction({ path: '/admin/set-role', actorId: 'director', actorRole: 'plant_director', targetId: 'director', targetRole: 'plant_director', requestedRole: 'system_admin' })).toMatch(/your own role/)
    expect(evaluateAdminAction({ path: '/admin/ban-user', actorId: 'director', actorRole: 'plant_director', targetId: 'other', targetRole: 'user' })).toMatch(/below your own privilege/)
  })

  it('keeps its rank as a target: only system and Heimdall administrators grant the role or administer its holder', () => {
    expect(roleRank('plant_director')).toBe(2)
    expect(HEIMDALL_ROLES.filter(actor => canGrantRole(actor, 'plant_director'))).toEqual(['system_admin', 'heimdall_admin'])
    expect(HEIMDALL_ROLES.filter(actor => canAdministerUser(actor, 'plant_director'))).toEqual(['system_admin', 'heimdall_admin'])
  })

  it('is refused by every Identity Studio write and is not let into the Studio', () => {
    expect((studioConfig.access as { roles: string[] }).roles).not.toContain('plant_director')
    expect(evaluateStudioWrite({ kind: 'system' }, director)).toMatch(/system administrators/)
    expect(evaluateStudioWrite({ kind: 'organization' }, director)).toMatch(/Heimdall administrators/)
    expect(evaluateStudioWrite({ kind: 'user', targetId: 'other', requestedRole: 'user', createsUser: false }, director, { id: 'other', role: 'user' })).toMatch(/may not administer users/)
    expect(evaluateStudioWrite({ kind: 'session', sessionId: 's' }, director, { id: 'other', role: 'user' })).toMatch(/may not administer users/)
  })

  it('BFF system administration routes ask for a policy the plant director does not hold', () => {
    const server = path.resolve(__dirname, '../../../src/frontend/web/server/api')
    const routes: Array<[string, RegExp]> = [
      ['analytics/audit-logs.get.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['system/mfa-policy.put.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['pki/trust-store/[id].delete.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      // Every write to global trust, like the backend's actions (review ui-02).
      ['pki/trust-store.post.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['pki/trust-store/[id]/disable.post.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['pki/trust-store/[id]/enable.post.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['pki/trust-store/[id]/organization.put.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['pki/ca/self-signed.post.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['pki/ca/csr.post.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['pki/ca/complete.post.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['pki/root-ca/import.post.ts', /requirePolicy\(event, 'SystemAdministration'\)/],
      ['security-groups/mappings/index.post.ts', /requirePolicy\(event, 'ItAdministration'\)/],
      ['security-groups/api-keys/index.post.ts', /requirePolicy\(event, 'ItAdministration'\)/],
      ['activedirectory/reconcile.post.ts', /requirePolicy\(event, 'ItAdministration'\)/]
    ]
    for (const [file, guard] of routes) expect(fs.readFileSync(path.join(server, file), 'utf-8'), file).toMatch(guard)
  })
})
