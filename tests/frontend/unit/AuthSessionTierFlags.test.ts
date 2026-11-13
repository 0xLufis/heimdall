import { describe, expect, it } from 'vitest'
import { useAuthSession } from '~/composables/useAuthSession'
import { dedicationTierOf, HEIMDALL_ROLES, roleInTier } from '~/utils/roles'

/**
 * The non-admin tier flags of useAuthSession (isEngineer, isEngineeringManager, dedicationTier, ...)
 * come from exact role sets in app/utils/roles.ts. They used to be substring regexes (`/engineer/`,
 * `/manager/`, `/admin/`), which matched any role containing the word.
 */
function flagsFor(role: string) {
  const session = useAuthSession()
  session.setSimulatedPersona({ id: `usr-${role}`, name: 'Tier Probe', email: 'tier@factory.test', role } as any)
  return session
}

// Expected holders per tier - the regex results for every real role, written out.
const EXPECTED: Record<string, string[]> = {
  isEngineeringManager: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'it_admin', 'it_site_admin', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'manager', 'operative_planner'],
  isGroupLeader: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'it_admin', 'it_site_admin', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'manager', 'operative_planner', 'group_leader', 'lead_engineer'],
  isShiftLeader: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'it_admin', 'it_site_admin', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'manager', 'operative_planner', 'group_leader', 'shift_leader'],
  isEngineer: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'it_admin', 'it_site_admin', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'manager', 'operative_planner', 'lead_engineer', 'controls_engineer', 'engineer'],
  isTechnician: ['system_admin', 'heimdall_admin', 'admin', 'plant_director', 'it_admin', 'it_site_admin', 'engineering_admin', 'plant_engineering_manager', 'senior_engineering_manager', 'manager', 'operative_planner', 'lead_engineer', 'controls_engineer', 'engineer', 'shift_leader', 'technician'],
  isPlantEngineeringManager: ['system_admin', 'plant_director', 'plant_engineering_manager'],
  isSeniorEngineeringManager: ['system_admin', 'plant_director', 'plant_engineering_manager', 'senior_engineering_manager'],
  isOperativePlanner: ['system_admin', 'plant_director', 'plant_engineering_manager', 'senior_engineering_manager', 'manager', 'operative_planner']
}

describe('useAuthSession tier flags follow app/utils/roles.ts', () => {
  for (const [flag, holders] of Object.entries(EXPECTED)) {
    it(flag, () => {
      for (const role of HEIMDALL_ROLES) {
        expect((flagsFor(role) as any)[flag].value, `${flag} for ${role}`).toBe(holders.includes(role))
      }
    })
  }

  it('derives the dedication tier from exact roles (plant director manages, like the other managers)', () => {
    expect(dedicationTierOf('plant_director')).toBe('manager')
    expect(dedicationTierOf('engineering_admin')).toBe('manager')
    expect(dedicationTierOf('operative_planner')).toBe('manager')
    expect(dedicationTierOf('lead_engineer')).toBe('group')
    expect(dedicationTierOf('shift_leader')).toBe('shift')
    expect(dedicationTierOf('technician')).toBe('self')
    expect(flagsFor('group_leader').dedicationTier.value).toBe('group')
  })

  it('does not match substrings or unknown roles', () => {
    for (const role of ['engineering_intern', 'team_lead', 'line_manager_assistant', 'admin_assistant']) {
      const s = flagsFor(role)
      expect(s.isEngineer.value, role).toBe(false)
      expect(s.isEngineeringManager.value, role).toBe(false)
      expect(s.isGroupLeader.value, role).toBe(false)
      expect(s.dedicationTier.value, role).toBe('self')
      expect(roleInTier(role, 'technician'), role).toBe(false)
    }
  })
})
