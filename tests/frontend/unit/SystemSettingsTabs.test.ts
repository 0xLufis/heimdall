import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import fs from 'node:fs'
import path from 'node:path'
import PageTabs from '~/components/common/PageTabs.vue'

/**
 * System settings at phone width: the section tabs are the shared `PageTabs` strip, which scrolls
 * sideways inside itself, and the button rows of the page and its tabs wrap instead of widening the
 * page (measured in the browser at 420 px: every tab, no sideways page scroll).
 */
const web = path.resolve(__dirname, '../../../src/frontend/web/app')
const page = fs.readFileSync(path.join(web, 'pages/dashboard/admin/system-settings.vue'), 'utf8')
const certificates = fs.readFileSync(path.join(web, 'components/admin/CertificatesSettingsTab.vue'), 'utf8')

describe('system settings sections', () => {
  it('uses the shared tab strip, with a panel per tab', () => {
    expect(page).toContain('<PageTabs v-model="activeTab" :tabs="SETTINGS_TABS"')
    // The hand-made strip (a row of buttons that set activeTab) is gone.
    expect(page).not.toMatch(/@click="activeTab = '/)
    const values = [...page.matchAll(/\{ value: '([a-z-]+)', label: '[^']+', icon: \w+ \}/g)].map(m => m[1])
    expect(values).toEqual(['auth', 'vlan-ad-import', 'certificates', 'agent-master', 'integrations', 'modules'])
    for (const value of values) {
      expect(page, value).toContain(`v-if="activeTab === '${value}'" id="system-settings-panel-${value}" role="tabpanel" aria-labelledby="system-settings-tab-${value}"`)
    }
  })

  it('the strip scrolls inside its own box and never wraps or widens the page', () => {
    const wrapper = mount(PageTabs, { props: { modelValue: 'a', tabs: [{ value: 'a', label: 'Authentication & MFA Governance' }, { value: 'b', label: 'Agent Runtime & Fleet Policy' }], idPrefix: 'system-settings' } })
    expect(wrapper.element.className).toContain('overflow-x-auto')
    expect(wrapper.get('[role="tablist"]').classes()).toContain('min-w-max')
    expect(wrapper.get('#system-settings-tab-b').attributes('aria-controls')).toBe('system-settings-panel-b')
  })

  it('button rows wrap at narrow widths', () => {
    // Page header (Refresh / Save), the agent tab's policy push row, the certificate cards' actions.
    expect(page).toMatch(/<div class="flex flex-wrap items-center gap-2">\s*<Button variant="outline" size="sm" @click="loadAllData"/)
    expect(page).toMatch(/<div class="flex flex-wrap items-center gap-x-3 gap-y-2">\s*<label v-if="isSystemAdmin"[^>]*data-testid="policy-push-all-orgs"/)
    expect(page).toMatch(/<div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3">\s*<div>\s*<CardTitle[^>]*>Edge Fleet Master Policy Template/)
    expect(certificates).not.toMatch(/<div class="flex items-center gap-2">\s*<(Button|RbacButton)/)
  })
})

describe('system settings wording (round 3 UI review)', () => {
  it('tab labels are short enough for the strip (the long ones were cut at 1500 px)', () => {
    const labels = [...page.matchAll(/\{ value: '[a-z-]+', label: '([^']+)', icon: \w+ \}/g)].map(m => m[1]!)
    expect(labels).toHaveLength(6)
    for (const label of labels) expect(label.length, label).toBeLessThanOrEqual(22)
  })

  it('descriptions name roles by label and pages by name, never the stored role id or a route path', () => {
    const template = page.slice(page.indexOf('<template>'))
    expect(template).not.toMatch(/<code[^>]*>(heimdall_admin|it_site_admin|it_admin|engineering_admin)<\/code>/)
    expect(template).not.toMatch(/<code[^>]*>\/dashboard\/users<\/code>/)
    expect(template).toContain("roleLabel('engineering_admin')")
    // MFA rules for a role show its label ("System administrator"), not "SystemAdministrator".
    expect(template).toContain("rule.targetType === 'role' ? enumLabel(rule.targetName) : rule.targetName")
  })
})
