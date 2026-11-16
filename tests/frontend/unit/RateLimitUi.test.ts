import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import ThrottledReportersPanel from '~/components/admin/ThrottledReportersPanel.vue'

/** System settings, agent tab: who the backend's rate limits are turning away (GET /api/v1/admin/rate-limits). */
const status = {
  enabled: true,
  limits: { anonymous: { permitLimit: 60, windowSeconds: 60 }, mqtt: { permitLimit: 600, windowSeconds: 60 } },
  throttled: [
    { scope: 'mqtt', reporter: 'IPC-L04-CONVEYOR-MAIN', rejected: 1842, firstRejectedAt: '2026-11-16T18:00:00Z', lastRejectedAt: '2026-11-16T18:09:30Z' },
    { scope: 'anonymous', reporter: '203.0.113.9', rejected: 7, firstRejectedAt: '2026-11-16T18:05:00Z', lastRejectedAt: '2026-11-16T18:05:40Z' }
  ]
}
let fetchMock: ReturnType<typeof vi.fn>
beforeEach(() => {
  fetchMock = vi.fn(async () => status)
  vi.stubGlobal('$fetch', fetchMock)
})
afterEach(() => vi.unstubAllGlobals())

describe('ThrottledReportersPanel', () => {
  it('lists who was turned away, newest first, with the limit each ran into', async () => {
    const wrapper = mount(ThrottledReportersPanel)
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/proxy/v1/admin/rate-limits')
    const rows = wrapper.findAll('tr[data-row-key]')
    expect(rows).toHaveLength(2)
    expect(rows[0]!.text()).toMatch(/IPC-L04-CONVEYOR-MAIN.*MQTT messages.*600 per 60 s.*1842/s)
    expect(rows[1]!.text()).toMatch(/203\.0\.113\.9.*Anonymous endpoints.*60 per 60 s.*7/s)
    expect(wrapper.text()).toContain('Rate limiting on')
  })

  it('names the refused kiosk station lookups instead of showing the raw scope', async () => {
    fetchMock.mockResolvedValue({
      enabled: true,
      limits: { 'kiosk-station-miss': { permitLimit: 60, windowSeconds: 60 } },
      throttled: [{ scope: 'kiosk-station-miss', reporter: '10.20.0.31', rejected: 12, firstRejectedAt: '2026-11-16T18:05:00Z', lastRejectedAt: '2026-11-16T18:05:40Z' }]
    })
    const wrapper = mount(ThrottledReportersPanel)
    await flushPromises()
    const row = wrapper.get('tr[data-row-key]').text()
    expect(row).toMatch(/10\.20\.0\.31.*Refused kiosk station lookups.*60 per 60 s.*12/s)
    expect(row).not.toContain('kiosk-station-miss')
  })

  it('says when nobody is throttled, when limiting is off, and when the status cannot be read', async () => {
    fetchMock.mockResolvedValue({ ...status, throttled: [] })
    const quiet = mount(ThrottledReportersPanel)
    await flushPromises()
    expect(quiet.text()).toContain('Nobody was turned away in the last 15 minutes.')
    fetchMock.mockResolvedValue({ enabled: false, limits: {}, throttled: [] })
    const off = mount(ThrottledReportersPanel)
    await flushPromises()
    expect(off.text()).toMatch(/Rate limiting off/)
    expect(off.text()).toContain('Rate limiting is switched off, so nothing is rejected.')
    fetchMock.mockRejectedValue({ statusCode: 403, data: { message: 'This needs system administration.' } })
    const refused = mount(ThrottledReportersPanel)
    await flushPromises()
    expect(refused.get('[data-testid="throttled-reporters-error"]').text()).toBe('This needs system administration.')
  })

  it('sits on the agent tab of the system settings', () => {
    const page = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/admin/system-settings.vue'), 'utf8')
    expect(page).toMatch(/activeTab === 'agent-master'[^\n]*\n[^\n]*\n\s*<ThrottledReportersPanel \/>/)
  })
})
