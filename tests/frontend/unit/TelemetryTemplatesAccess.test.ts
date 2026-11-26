import { describe, it, expect, vi, afterEach } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { useTelemetryTemplates } from '~/composables/useTelemetryTemplates'

/**
 * Review r10: a controls engineer got 403 from `GET /api/telemetry/templates` (the backend system setting
 * `TelemetryTemplates`, SystemAdministration) while the page offered an editable designer, because it checked
 * EndpointConfigManagement. The page now follows the backend's policy and the server's real answer.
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

  it('the page locks editing by SystemAdministration and the server answer, not by EndpointConfigManagement', () => {
    const page = readFileSync(resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/telemetry/templates.vue'), 'utf8')
    expect(page).toMatch(/canEditTemplates = computed\(\(\) => canAdministerSystem\.value && !accessDenied\.value\)/)
    expect(page).not.toMatch(/capability="canManageEndpoints"/)
    expect(page).toMatch(/<label v-if="!editDenied"/) // Import JSON
  })
})
