import { afterEach, describe, expect, it } from 'vitest'
import { useAppI18n } from '~/composables/useAppI18n'
import { HEIMDALL_ROLES, roleLabel } from '~/utils/roles'
import { localizedRoleLabel } from '~/utils/roleDisplay'
import { localizedStoredTargetLabel, localizedTargetLabel, targetLabel } from '~/utils/escalationMatrix'
import en from '~/locales/en/common.json'

/**
 * Texts shared by several translated areas: role names and the escalation targets the server composes from a role
 * (docs/guide/TRANSLATION.md). Stored names (a group, a person, a label someone typed) stay as stored.
 */
afterEach(() => useAppI18n().setLocale('en'))

describe('role names follow the language', () => {
  it('every catalogue role has a translated name, and English matches the catalogue', () => {
    expect(Object.keys(en.roles).sort()).toEqual([...HEIMDALL_ROLES].sort())
    for (const role of HEIMDALL_ROLES) expect(localizedRoleLabel(role), role).toBe(roleLabel(role))
  })

  it('in Hungarian', () => {
    useAppI18n().setLocale('hu')
    expect(localizedRoleLabel('technician')).toBe('Karbantartó')
    expect(localizedRoleLabel('shift_leader')).toBe('Műszakvezető')
    expect(localizedRoleLabel('plant_director')).toBe('Üzemigazgató')
    expect(localizedRoleLabel(undefined)).toBe('Felhasználó')
    expect(localizedRoleLabel('custom_role')).toBe('custom_role')
    // The English catalogue name the BFF and policy texts use does not change.
    expect(roleLabel('technician')).toBe('Maintenance Technician')
  })
})

describe('escalation targets composed from a role follow the language', () => {
  it('a role target with its default English label shows the translated role', () => {
    useAppI18n().setLocale('hu')
    expect(localizedTargetLabel('Role', 'shift_leader', 'Shift leader')).toBe('Műszakvezető')
    expect(localizedTargetLabel('Role', 'plant_director', 'Plant director')).toBe('Üzemigazgató')
    expect(localizedTargetLabel('Role', 'manager', 'Manager')).toBe('Üzemvezető')
    expect(localizedTargetLabel('Role', 'manager', 'Role manager')).toBe('Üzemvezető')
    expect(localizedTargetLabel('Role', 'technician', '')).toBe('Karbantartó')
    expect(localizedTargetLabel('DedicatedEngineer', null, 'Responsible engineer (dedications)')).toBe('Felelős mérnök')
    // History entries carry no role code: the role is recognised from its default label.
    expect(localizedTargetLabel('Role', null, 'Plant director')).toBe('Üzemigazgató')
    expect(localizedStoredTargetLabel('Shift leader')).toBe('Műszakvezető')
    expect(targetLabel({ kind: 'Role', value: 'shift_leader', label: 'Shift leader' })).toBe('Műszakvezető')
    expect(targetLabel(null)).toBe('Nincs hozzárendelve')
  })

  it('a custom or stored name stays as stored', () => {
    useAppI18n().setLocale('hu')
    expect(localizedTargetLabel('Role', 'shift_leader', 'Night shift coordinators')).toBe('Night shift coordinators')
    expect(localizedTargetLabel('PersonnelGroup', 'g1', 'Process Engineering')).toBe('Process Engineering')
    expect(localizedTargetLabel('User', 'u1', 'Ada Ampere')).toBe('Ada Ampere')
    expect(localizedStoredTargetLabel('Ada Ampere')).toBe('Ada Ampere')
  })

  it('reads unchanged in English', () => {
    expect(localizedTargetLabel('Role', 'shift_leader', 'Shift leader')).toBe('Shift leader')
    expect(localizedTargetLabel('Role', 'shift_leader', '')).toBe('Shift Leader')
    expect(targetLabel({ kind: 'DedicatedEngineer', value: null, label: null })).toBe('Responsible engineer')
  })
})
