import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createRouter, createMemoryHistory } from 'vue-router'

/**
 * The kiosk page (pages/terminal/machine/[id].vue) mounted against a stubbed BFF: what an operator sees
 * for real, missing and stale station data, and what the page sends.
 */

// The maintenance hub: tests push station telemetry events into the page's live stream.
const hub = vi.hoisted(() => ({ handlers: [] as Array<(ev: any) => void> }))
vi.mock('~/services/maintenance', () => ({
  getMaintenanceService: () => ({
    subscribeToEvents: (handler: (ev: any) => void) => {
      hub.handlers.push(handler)
      return () => { hub.handlers = hub.handlers.filter(h => h !== handler) }
    },
    subscribeStations: () => () => {}
  })
}))

const STATION_ID = '30303030-3030-4030-8030-303030303030'

function stationResponse(over: Record<string, any> = {}) {
  return {
    machine: {
      id: STATION_ID, name: 'OP70 Press', displayName: 'OP70 Press', customIdentifier: 'LINE9-OP70',
      machineType: null, groupId: null, status: 'active', controllers: [], responsibleTeams: []
    },
    telemetry: null,
    recentTickets: [],
    workstation: { terminalMode: 'TouchscreenKiosk', authenticatedVia: 'WorkstationToken', readOnly: true, workstationId: 'pc-9', workstationHostname: 'IPC-L09-OP70' },
    ...over
  }
}

const telemetry = (over: Record<string, any> = {}) => ({
  state: 'RUNNING', lastDataAt: new Date().toISOString(), cycleTimeMs: null, spindleRpm: null, temperatureC: null,
  vibrationMmS: null, powerKw: null, totalPartsProduced: null, scrapParts: null, oee: null, ...over
})

let fetchMock: ReturnType<typeof vi.fn>
let answer: (url: string, options: any) => Promise<any>

async function openPage(path = '/terminal/machine/LINE9-OP70') {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/terminal/machine/:id', component: { render: () => null } }]
  })
  await router.push(path)
  await router.isReady()
  const page = (await import('~/pages/terminal/machine/[id].vue')).default
  const wrapper = mount(page, { global: { plugins: [router] } })
  await flushPromises()
  return { wrapper, router }
}

const tile = (wrapper: Awaited<ReturnType<typeof openPage>>['wrapper'], name: string) =>
  wrapper.get(`[data-testid="terminal-telemetry-${name}"]`).text().replace(/\s+/g, ' ').trim()

function emitStationSample(summary: Record<string, unknown>) {
  for (const handler of hub.handlers) handler({ type: 'StationOscillationReceived', stationName: 'LINE9-OP70', summary: { stationId: STATION_ID, ...summary } })
}

beforeEach(() => {
  hub.handlers = []
  vi.stubGlobal('definePageMeta', vi.fn())
  vi.stubGlobal('useHead', vi.fn())
  answer = async () => stationResponse()
  fetchMock = vi.fn((url: string, options: any) => answer(url, options))
  vi.stubGlobal('$fetch', fetchMock)
})
afterEach(() => {
  vi.unstubAllGlobals()
})

describe('kiosk page: station telemetry (review terminal-03, terminal-19)', () => {
  it('shows the station\'s real readings, 0 as 0, No data for what it did not report, and no invented tiles', async () => {
    answer = async () => stationResponse({ telemetry: telemetry({ cycleTimeMs: 0, spindleRpm: 1200, vibrationMmS: 1.25, totalPartsProduced: 4211, scrapParts: 0 }) })
    const { wrapper } = await openPage()

    expect(tile(wrapper, 'state')).toBe('RUNNING')
    expect(tile(wrapper, 'cycle')).toBe('0 ms')
    expect(tile(wrapper, 'temperature')).toBe('No data')
    expect(tile(wrapper, 'vibration')).toBe('1.25 mm/s')
    expect(tile(wrapper, 'rpm')).toBe('1,200 rpm')
    expect(tile(wrapper, 'parts')).toBe('4,211')
    expect(tile(wrapper, 'scrap')).toBe('Scrap: 0')
    const text = wrapper.text()
    for (const invented of ['1240.5', '44.8', '1.24 ', '4,890', '149.2', 'Hydraulic', 'TwinCAT', 'Nominal: 1200', 'Limit: 65.0', 'ISO 10816', 'Shift Target']) {
      expect(text).not.toContain(invented)
    }
  })

  it('says No data on every tile while the station has no snapshot', async () => {
    const { wrapper } = await openPage()
    for (const name of ['state', 'cycle', 'temperature', 'vibration', 'rpm', 'parts']) expect(tile(wrapper, name)).toBe('No data')
    expect(tile(wrapper, 'freshness')).toBe('No data')
  })

  it('marks STALE and OFFLINE values as the last ones, with their time', async () => {
    answer = async () => stationResponse({ telemetry: telemetry({ state: 'STALE', lastDataAt: '2026-11-17T08:05:00Z', cycleTimeMs: 1180.4 }) })
    const { wrapper } = await openPage()
    expect(tile(wrapper, 'state')).toBe('STALE')
    expect(tile(wrapper, 'freshness')).toMatch(/^Last value at 17 Nov, \d{2}:05$/)
    expect(tile(wrapper, 'cycle')).toBe('1,180.4 ms')
  })

  it('the compact overlay shows the same real values', async () => {
    answer = async () => stationResponse({ telemetry: telemetry({ state: 'OFFLINE', lastDataAt: '2026-11-17T08:05:00Z', vibrationMmS: 0 }) })
    const { wrapper } = await openPage('/terminal/machine/LINE9-OP70?overlay=1')
    expect(wrapper.find('[data-testid="terminal-overlay"]').exists()).toBe(true)
    expect(tile(wrapper, 'state')).toBe('OFFLINE')
    expect(tile(wrapper, 'vibration')).toBe('0')
    expect(tile(wrapper, 'cycle')).toBe('No data')
    expect(tile(wrapper, 'freshness')).toMatch(/^Last value at /)
  })

  it('takes a reported 0 and a reported state from the live stream (sessions have no snapshot)', async () => {
    answer = async () => stationResponse({ workstation: { authenticatedVia: 'OperatorSession' } })
    const { wrapper } = await openPage()
    expect(tile(wrapper, 'cycle')).toBe('No data')

    emitStationSample({ cycleTimeMs: 0, vibrationMmS: 0, temperatureC: 38.5, operationalStatus: 'RUNNING' })
    await flushPromises()
    expect(tile(wrapper, 'cycle')).toBe('0 ms')
    expect(tile(wrapper, 'vibration')).toBe('0 mm/s')
    expect(tile(wrapper, 'temperature')).toBe('38.5 °C')
    expect(tile(wrapper, 'state')).toBe('RUNNING')
    // RUNNING (the stream's word for it) is shown as running, not as a warning.
    expect(wrapper.get('[data-testid="terminal-telemetry-state"]').classes()).toContain('text-emerald-400')
  })

  it('a stream sample without a state does not put the stream\'s OFFLINE placeholder over the snapshot\'s state', async () => {
    answer = async () => stationResponse({ telemetry: telemetry({ state: 'RUNNING', cycleTimeMs: 1200 }) })
    const { wrapper } = await openPage()
    emitStationSample({ cycleTimeMs: 1190 })
    await flushPromises()
    expect(tile(wrapper, 'cycle')).toBe('1,190 ms')
    expect(tile(wrapper, 'state')).toBe('RUNNING')
  })
})
