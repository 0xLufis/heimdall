import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { isGlobalOuApprovalReadOnly } from '~/utils/pki'

// GET /api/activedirectory/ous names the organisation of the approval that applies (organizationId:
// the caller's own, null for a global one set by a platform administrator). Tenants see a global
// approval read-only; the backend never lets them change it (they record their own instead).

describe('isGlobalOuApprovalReadOnly', () => {
  it('locks an approved global OU for tenants only', () => {
    expect(isGlobalOuApprovalReadOnly({ isApproved: true, organizationId: null }, false)).toBe(true)
    expect(isGlobalOuApprovalReadOnly({ isApproved: true }, false)).toBe(true)
    expect(isGlobalOuApprovalReadOnly({ isApproved: true, organizationId: null }, true)).toBe(false)
  })

  it('leaves the tenant\'s own approvals and unapproved OUs editable', () => {
    expect(isGlobalOuApprovalReadOnly({ isApproved: true, organizationId: 'org-a' }, false)).toBe(false)
    expect(isGlobalOuApprovalReadOnly({ isApproved: false, organizationId: null }, false)).toBe(false)
    expect(isGlobalOuApprovalReadOnly(null, false)).toBe(false)
  })
})

describe('security groups page: OU governance actions', () => {
  const page = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/security-groups.vue'), 'utf-8')
  const actions = page.slice(page.indexOf('v-if="ouReadOnly(ou)"'), page.indexOf('Fold Host Details'))

  it('decides read-only from the platform-admin role and the approval\'s organisation', () => {
    expect(page).toMatch(/const ouReadOnly = \(ou: AdOuItem\) => isGlobalOuApprovalReadOnly\(ou, isPlatformAdminRole\(userRole\.value\)\)/)
  })

  it('replaces the primary action and hides every governance menu item on a read-only row', () => {
    expect(actions).toMatch(/v-if="ouReadOnly\(ou\)"/)
    expect(actions).toMatch(/v-else-if="!\(ou\.accessLevel === 'read_write' && ou\.isApproved\)"/)
    const menuItems = [...actions.matchAll(/<DropdownMenuItem[^>]*?v-if="([^"]+)"[^>]*?@click="handleSetOuGovernance/gs)].map(m => m[1])
    expect(menuItems).toHaveLength(3)
    for (const condition of menuItems) expect(condition).toContain('!ouReadOnly(ou)')
  })

  it('marks global approvals for everyone', () => {
    expect(page).toMatch(/v-if="ou\.isApproved && !ou\.organizationId"[\s\S]{0,200}data-testid="ou-approval-global"/)
  })
})
