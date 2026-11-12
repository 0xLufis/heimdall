import { describe, it, expect } from 'vitest'
import { useAuthSession } from '../../../src/frontend/web/app/composables/useAuthSession'
import { HEIMDALL_ROLES, POLICY_ROLES, USER_ADMIN_ROLES } from '../../../src/frontend/web/app/utils/roles'

// useAuthSession's administrator / capability flags must agree with the backend policy role sets
// (app/utils/roles.ts mirrors Program.cs), not with substring regexes.
function flagsFor(role: string | null) {
  const session = useAuthSession()
  session.setAdminRoleDelegation({ heimdallAdminIsPseudoItAdmin: false, allowEngineeringAdminUserCreation: true })
  session.setSimulatedPersona({ id: `usr-${role}`, name: 'Flag Probe', email: 'probe@factory.test', role } as any)
  return session
}

const includes = (list: readonly string[], role: string) => list.includes(role)

describe('useAuthSession flags follow the backend policies', () => {
  for (const role of HEIMDALL_ROLES) {
    it(`${role}`, () => {
      const s = flagsFor(role)
      expect(s.isSystemAdmin.value).toBe(role === 'system_admin')
      expect(s.canAdministerSystem.value).toBe(includes(POLICY_ROLES.SystemAdministration, role))
      expect(s.isItAdmin.value).toBe(includes(POLICY_ROLES.ItAdministration, role))
      expect(s.isEngineeringAdmin.value).toBe(includes(POLICY_ROLES.EngineeringAdministration, role))
      expect(s.canManageFunctionalSettings.value).toBe(includes(POLICY_ROLES.FunctionalSettingsManagement, role))
      expect(s.canManageEndpoints.value).toBe(includes(POLICY_ROLES.EndpointConfigManagement, role))
      expect(s.canExecuteRemote.value).toBe(includes(POLICY_ROLES.RemoteExecution, role))
      expect(s.canApproveLineStops.value).toBe(includes(POLICY_ROLES.LineStopRequest, role))
      expect(s.canManageUsers.value).toBe(includes(USER_ADMIN_ROLES, role))
    })
  }

  it('does not treat substrings or unknown roles as administrators', () => {
    for (const role of ['sysadmin', 'not_an_admin', 'admin_assistant', 'it_admin_trainee']) {
      const s = flagsFor(role)
      expect(s.isSystemAdmin.value, role).toBe(false)
      expect(s.isAdmin.value, role).toBe(false)
      expect(s.isItAdmin.value, role).toBe(false)
      expect(s.canAdministerSystem.value, role).toBe(false)
      expect(s.canManageUsers.value, role).toBe(false)
    }
  })

  it('a user without a role gets the default role, not admin', () => {
    const s = flagsFor(null)
    expect(s.userRole.value).toBe('user')
    expect(s.isAdmin.value).toBe(false)
    expect(s.canAdministerSystem.value).toBe(false)
  })

  it('engineering administrators manage users only while the delegation switch allows it', () => {
    const s = flagsFor('engineering_admin')
    expect(s.canManageUsers.value).toBe(true)
    s.setAdminRoleDelegation({ allowEngineeringAdminUserCreation: false })
    expect(s.canManageUsers.value).toBe(false)
    s.setAdminRoleDelegation({ allowEngineeringAdminUserCreation: true })
  })
})
