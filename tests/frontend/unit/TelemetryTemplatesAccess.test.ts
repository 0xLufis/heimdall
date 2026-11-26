import { describe, it, expect, vi, afterEach } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { useTelemetryTemplates } from '~/composables/useTelemetryTemplates'
import { roleSatisfies } from '~~/shared/roles'

/**
 * Review r10: the page offered an editable designer the backend refused (403). Owner decision 2026-11-26: controls
 * engineers have telemetry rights by default, so the saved templates are now per organisation and replaced under
 * EndpointConfigManagement (`TelemetryTemplatesController`). The page follows that policy and the server's real answer.
 */
describe('telemetry templates access', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('a refused read (403) is recorded as access denied, not as an empty list', async () => {
    vi.stubGlobal('$fetch', vi.fn().mockRejectedValue({ statusCode: 403, data: { message: 'Forbidden' } }))
    const { fetchTemplates, accessDenied, error } = useTelemetryTemplates()
    await fetchTemplates()
    expect(accessDenied.value).toBe(true)
    expect(error.value).toBeTruthy()
  })

  it('another failure is not taken for a refusal', async () => {
    vi.stubGlobal('$fetch', vi.fn().mockRejectedValue({ statusCode: 502 }))
    const { fetchTemplates, accessDenied } = useTelemetryTemplates()
    await fetchTemplates()
    expect(accessDenied.value).toBe(false)
  })

  it('the page unlocks editing by EndpointConfigManagement (controls engineers included) and locks on a refused read', () => {
    const page = readFileSync(resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/telemetry/templates.vue'), 'utf8')
    expect(page).toMatch(/canEditTemplates = computed\(\(\) => canManageEndpoints\.value && !accessDenied\.value\)/)
    expect(page).not.toMatch(/canAdministerSystem/)
    expect(page).toMatch(/<label v-if="!editDenied"/) // Import JSON
  })

  it('controls engineers hold the capability that unlocks the page, and still not remote execution', () => {
    expect(roleSatisfies('controls_engineer', 'EndpointConfigManagement')).toBe(true)
    expect(roleSatisfies('controls_engineer', 'RemoteExecution')).toBe(false)
    expect(roleSatisfies('controls_engineer', 'EngineeringAdministration')).toBe(false)
  })
})
