import { describe, it, expect } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { isGlobalRow, isGlobalRowReadOnly } from '~/utils/tenantRows'

// Lua scripts and the delegation catalogues (technician rules, absences, recipes, personnel groups)
// carry organizationId since backend security round 2; global rows (no organisation) are read-only
// for tenants and the backend answers 403 when a tenant changes or deletes one.
const web = resolve(__dirname, '../../../src/frontend/web')
const source = (path: string) => readFileSync(resolve(web, path), 'utf8')

describe('global (platform-owned) rows', () => {
  it('a row without an organisation is global; tenants see it read-only, platform admins do not', () => {
    for (const row of [{ organizationId: null }, { organizationId: '' }, {}]) {
      expect(isGlobalRow(row)).toBe(true)
      expect(isGlobalRowReadOnly(row, false)).toBe(true)
      expect(isGlobalRowReadOnly(row, true)).toBe(false)
    }
    expect(isGlobalRow({ organizationId: 'org-a' })).toBe(false)
    expect(isGlobalRowReadOnly({ organizationId: 'org-a' }, false)).toBe(false)
    expect(isGlobalRow(null)).toBe(false)
    expect(isGlobalRowReadOnly(undefined, false)).toBe(false)
  })

  it('the Lua console offers "Save as copy" instead of Save / Delete on a global script', () => {
    const page = source('app/pages/dashboard/scripts/index.vue')
    expect(page).toMatch(/const selectedReadOnly = computed\(\(\) => isGlobalRowReadOnly\(selectedScript\.value, hasPlantWideAccess\(userRole\.value\)\)\)/)
    expect(page).toMatch(/v-if="!selectedReadOnly"[\s\S]*@click="handleSave\(\)"/)
    expect(page).toMatch(/@click="handleSave\(\{ asCopy: true \}\)"/)
    expect(page).toMatch(/v-if="selectedScriptId && !selectedReadOnly"/)
  })

  it('technician rules and absences hide delete / return on global rows and toast a refusal', () => {
    const manager = source('app/components/tickets/DelegationsManager.vue')
    expect(manager).toMatch(/readOnlyRow\(rule\) \? \[\] :/)
    expect(manager).toMatch(/v-if="readOnlyRow\(rule\)"/)
    expect(manager).toMatch(/toast\.error\(fetchErrorMessage\(err, 'The rule could not be deleted\.'\)\)/)
    expect(manager).toMatch(/toast\.error\(fetchErrorMessage\(err, 'The absence could not be removed\.'\)\)/)
    expect(manager).toMatch(/v-if="absenceOfTech\(tech\) && !readOnlyRow\(absenceOfTech\(tech\)\)"/)
  })
})
