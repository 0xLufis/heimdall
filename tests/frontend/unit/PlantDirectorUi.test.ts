import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { useAuthSession } from '~/composables/useAuthSession'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { navMenu } from '~/constants/menus'
import * as appRoles from '~/utils/roles'
import * as sharedRoles from '~~/shared/roles'
import { grantableRoles, roleDescription } from '~/utils/roles'

/**
 * The UI half of the plant director rule (owner decision 2026-11-16; BFF half:
 * PlantDirectorAccess.test.ts): plant data in every organisation, read and write, and no system
 * administration. Administration entries and controls are locked or hidden instead of answering 403.
 */
function sessionFor(role: string) {
  const session = useAuthSession()
  session.setAdminRoleDelegation({ heimdallAdminIsPseudoItAdmin: false, allowEngineeringAdminUserCreation: true })
  session.setSimulatedPersona({ id: `usr-${role}`, name: 'Probe', email: 'probe@factory.test', role } as never)
  return session
}

describe('one role catalogue', () => {
  it('app/utils/roles re-exports every name of shared/roles, as the same objects', () => {
    for (const name of Object.keys(sharedRoles)) {
      expect((appRoles as Record<string, unknown>)[name], name).toBe((sharedRoles as Record<string, unknown>)[name])
    }
    const source = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/utils/roles.ts'), 'utf-8')
    expect(source).not.toMatch(/export (const|function) /)
  })

  it('describes the plant director by what it may and may not do', () => {
    expect(roleDescription('plant_director')).toMatch(/every organization/)
    expect(roleDescription('plant_director')).toMatch(/No system administration/)
  })
})

describe('plant director in the UI', () => {
  it('holds the plant-data capabilities in every organisation', () => {
    const s = sessionFor('plant_director')
    for (const flag of ['canAccessEveryOrganization', 'canManageOrganizations', 'canManageEndpoints', 'canExecuteRemote', 'canManageFunctionalSettings', 'canApproveLineStops'] as const) {
      expect(s[flag].value, flag).toBe(true)
    }
  })

  it('holds no administration capability', () => {
    const s = sessionFor('plant_director')
    for (const flag of ['canAdministerSystem', 'canManageUsers', 'canCreateRoles', 'canManageActiveDirectory', 'isItAdmin', 'isSystemAdmin', 'canManagePlugins'] as const) {
      expect(s[flag].value, flag).toBe(false)
    }
    expect(grantableRoles('plant_director')).toEqual([])
  })

  it('sees administration entries locked or hidden, and Organizations open', () => {
    sessionFor('plant_director')
    const { checkCapability, getCapabilityTooltip } = useRbacPermission()
    const items = navMenu.flatMap(g => g.items) as Array<{ link: string; requiredCapability?: string; hideWhenUnauthorized?: boolean }>
    const permitted = (link: string) => {
      const item = items.find(i => i.link === link)!
      return !item.requiredCapability || checkCapability(item.requiredCapability)
    }
    for (const link of ['/dashboard/users', '/dashboard/security-groups', '/dashboard/admin/pki', '/dashboard/admin/system-settings', '/admin/studio']) {
      expect(permitted(link), link).toBe(false)
    }
    expect(items.find(i => i.link === '/admin/studio')!.hideWhenUnauthorized).toBe(true)
    for (const link of ['/dashboard/organizations', '/dashboard/machines', '/dashboard/tickets', '/dashboard/scripts', '/dashboard/telemetry/configure']) {
      expect(permitted(link), link).toBe(true)
    }
    expect(getCapabilityTooltip('canAdministerSystem')).not.toMatch(/or Plant Director/)
  })

  it('platform administrators keep administration, tenant roles keep neither', () => {
    const admin = sessionFor('heimdall_admin')
    expect(admin.canAdministerSystem.value).toBe(true)
    expect(admin.canAccessEveryOrganization.value).toBe(true)
    const tech = sessionFor('technician')
    expect(tech.canAccessEveryOrganization.value).toBe(false)
    expect(tech.canManageOrganizations.value).toBe(false)
    sessionFor('user').setSimulatedPersona({ id: 'g', name: 'Granted', email: 'g@factory.test', role: 'technician', permissions: 'organizations.manage' } as never)
    expect(useAuthSession().canManageOrganizations.value).toBe(true)
  })

  it('administration pages decide access in the browser instead of loading into 403s', () => {
    const pages = path.resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard')
    expect(fs.readFileSync(path.join(pages, 'admin/system-settings.vue'), 'utf-8')).toMatch(/usePageAccess\(mayOpenPage/)
    expect(fs.readFileSync(path.join(pages, 'security-groups.vue'), 'utf-8')).toMatch(/usePageAccess\(canApproveOus/)
    expect(fs.readFileSync(path.join(pages, 'admin/pki/index.vue'), 'utf-8')).toMatch(/pki-forbidden/)
  })
})
