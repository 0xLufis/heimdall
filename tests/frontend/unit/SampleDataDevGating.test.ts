import { describe, expect, it } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

/**
 * Sample literals that only a dev build may contain. A production `nuxi build` replaces
 * `__HEIMDALL_DEV__` with `false` and drops a `__HEIMDALL_DEV__ ? [...] : []` literal; an ungated
 * literal ships in the release bundle even when a runtime flag keeps it from being served
 * (tools/check_frontend_release.py greps the build output for some of them).
 */
const WEB = resolve(__dirname, '../../../src/frontend/web')
const source = (relative: string) => readFileSync(resolve(WEB, relative), 'utf8')

function expectDevGated(relative: string, declaration: string) {
  const text = source(relative)
  const at = text.indexOf(declaration)
  expect(at, `${declaration} in ${relative}`).toBeGreaterThanOrEqual(0)
  const line = text.slice(at, text.indexOf('\n', at))
  expect(line, `${relative}: ${declaration} must be a __HEIMDALL_DEV__ ? [...] : [] literal`).toMatch(/=\s*__HEIMDALL_DEV__\s*\?/)
}

describe('sample literals are compiled into dev builds only', () => {
  it.each([
    ['server/api/inventory/tree.get.ts', 'const SEED_MACHINES'],
    ['server/api/inventory/tree.get.ts', 'const SEED_CLIENTS'],
    ['server/api/inventory/filter.ts', 'const SEED_INVENTORY'],
    ['server/utils/partsInventoryStore.ts', 'const DEV_SEED_TAGS'],
    ['server/utils/technicianRulesStore.ts', 'export const SEEDED_CANDIDATES'],
    ['server/utils/technicianRulesStore.ts', 'const INITIAL_TEAMS_OOO'],
    ['app/composables/useAuthSession.ts', 'export const DEMO_PERSONAS'],
    ['app/components/ui/qr-scanner/QrScanner.vue', 'const quickTestPresets'],
    ['app/components/admin/RootCertImportModal.vue', 'const DEV_SAMPLE_CA_PEM']
  ])('%s %s', (file, declaration) => {
    expectDevGated(file, declaration)
  })

  it('the tickets page opens the QR generator without a hard-wired sample station', () => {
    const page = source('app/pages/dashboard/tickets/index.vue')
    expect(page).not.toContain('STATION-OP10-01')
    expect(page).not.toContain('OP10 Machining Cell')
  })

  it.each([
    'app/components/layout/AppSidebar.vue',
    'app/layouts/dashboard.vue',
    'app/components/settings/SettingsSecurityTab.vue'
  ])('%s shows no invented identity while the session is missing', (file) => {
    const text = source(file)
    expect(text).not.toContain('admin@heimdall.dev')
    expect(text).not.toContain('user@heimdall.dev')
  })

  it('suggests existing organisations, not invented ones, for a security-group mapping', () => {
    const page = source('app/pages/dashboard/security-groups.vue')
    expect(page).not.toContain('Line 06 – Battery Module Line')
    expect(page).toContain('useOrganizationNames()')
  })

  it('the telemetry template probe preview (random values) is a dev aid, labelled as a simulation', () => {
    const page = source('app/pages/dashboard/telemetry/templates.vue')
    expect(page).toMatch(/const simulatorAvailable = computed\(\(\) => __HEIMDALL_DEV__ && enableDevFeatures\.value\)/)
    expect(page).toMatch(/v-if="simulatorAvailable"[\s\S]*data-testid="template-simulator-tab"/)
    expect(page).toContain('v-if="simulatorAvailable && activeTab === \'simulator\'"')
    expect(page).toContain('Nothing is read from a device.')
    expect(source('app/composables/useTelemetryTemplates.ts')).toMatch(/simulateEvaluation = [^\n]*\n\s*if \(!__HEIMDALL_DEV__\) return null/)
  })

  it('the root CA import offers its sample certificate only in dev builds with dev features on', () => {
    const modal = source('app/components/admin/RootCertImportModal.vue')
    expect(modal).toMatch(/const sampleCertAvailable = computed\(\(\) => __HEIMDALL_DEV__ && /)
    expect(modal).toContain('v-if="sampleCertAvailable"')
    // The PEM appears once, inside the dev-gated literal.
    expect(modal.split('-----BEGIN CERTIFICATE-----\nMIIDkTCC').length).toBe(2)
  })
})
