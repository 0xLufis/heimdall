import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import {
  DIRECTORY_MAPPING_PLATFORM_ONLY_ROLES,
  HEIMDALL_ROLES,
  isDirectoryMappingReadOnly,
  mappableDirectoryRoles
} from '../../../src/frontend/web/shared/roles'

// Review r9 C-1: a tenant IT administrator maps directory groups only to roles below IT and engineering
// administration (backend `SecurityGroupMappingRules.PlatformOnlyRoles`, 400 on create, 403 on changing or
// deleting an existing such mapping). The page offers only what the backend accepts.

const root = path.resolve(__dirname, '../../..')

describe('directory group mappings: roles a tenant may map', () => {
  it('mirrors the backend list of platform-only roles exactly', () => {
    const rules = fs.readFileSync(path.join(root, 'src/backend/Heimdall.Backend.Api/Security/SecurityGroupMappingRules.cs'), 'utf-8')
    const block = rules.slice(rules.indexOf('PlatformOnlyRoles ='), rules.indexOf('};', rules.indexOf('PlatformOnlyRoles =')))
    const constants = fs.readFileSync(path.join(root, 'src/shared/Heimdall.Contracts/Security/SecurityConstants.cs'), 'utf-8')
    const names = [...block.matchAll(/HeimdallRoles\.(\w+)/g)].map(m => m[1])
    const values = names.map(name => new RegExp(`const string ${name} = "([a-z_]+)"`).exec(constants)?.[1])
    expect(values).not.toContain(undefined)
    expect([...values].sort()).toEqual([...DIRECTORY_MAPPING_PLATFORM_ONLY_ROLES].sort())
  })

  it('offers a tenant IT administrator only the roles below IT and engineering administration', () => {
    const offered = mappableDirectoryRoles('it_admin')
    for (const role of DIRECTORY_MAPPING_PLATFORM_ONLY_ROLES) expect(offered).not.toContain(role)
    expect(offered).toContain('engineer')
    expect(offered).toContain('group_leader')
    expect(offered).toContain('user')
    expect(mappableDirectoryRoles('it_site_admin')).toEqual(offered)
  })

  it('offers every role to platform administrators', () => {
    expect(mappableDirectoryRoles('system_admin')).toEqual([...HEIMDALL_ROLES])
    expect(mappableDirectoryRoles('heimdall_admin')).toEqual([...HEIMDALL_ROLES])
    // The plant director has plant-wide access but no system administration: tenant rule.
    expect(mappableDirectoryRoles('plant_director')).not.toContain('it_admin')
  })

  it('shows an existing administrative mapping read-only to tenants only', () => {
    expect(isDirectoryMappingReadOnly({ mappedRole: 'engineering_admin' }, 'it_admin')).toBe(true)
    expect(isDirectoryMappingReadOnly({ mappedRole: 'it_admin' }, 'it_admin')).toBe(true)
    expect(isDirectoryMappingReadOnly({ mappedRole: 'engineer' }, 'it_admin')).toBe(false)
    expect(isDirectoryMappingReadOnly({ mappedRole: 'engineering_admin' }, 'system_admin')).toBe(false)
    expect(isDirectoryMappingReadOnly(null, 'it_admin')).toBe(false)
  })
})

describe('security groups page uses the rule', () => {
  const page = fs.readFileSync(path.join(root, 'src/frontend/web/app/pages/dashboard/security-groups.vue'), 'utf-8')

  it('builds the role picker from mappableDirectoryRoles, not the whole catalogue', () => {
    expect(page).toMatch(/mappableDirectoryRoles\(userRole\.value\)/)
    expect(page).not.toMatch(/const rolesList = \[\.\.\.HEIMDALL_ROLES\]/)
  })

  it('locks toggle and delete of a read-only mapping and says why', () => {
    expect(page).toMatch(/const mappingReadOnly = \(m: SecurityGroupMapping\) => isDirectoryMappingReadOnly\(m, userRole\.value\)/)
    expect(page).toMatch(/:has-permission="canApproveOus && !mappingReadOnly\(m\)"/)
    expect(page).toMatch(/:disabled="mappingReadOnly\(m\)"/)
    expect(page).toMatch(/<ReadOnlyNotice[\s\S]{0,200}DIRECTORY_MAPPING_PLATFORM_ONLY_REASON/)
  })
})
