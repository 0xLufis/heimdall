import { describe, it, expect, beforeEach, vi } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { nextTick } from 'vue'
import { mount } from '@vue/test-utils'
import { useTelemetryStream } from '~/composables/useTelemetryStream'
import { useTelemetryMetrics } from '~/composables/useTelemetryMetrics'
import { pinnedReading, formatPinnedValue } from '~/utils/pinnedTelemetry'
import type { StationOscillationData, StationTelemetryKpi } from '~/composables/useStationTelemetry'
import LiveTelemetryGrid from '~/components/telemetry/LiveTelemetryGrid.vue'
import PinnedTelemetryWidgets from '~/components/dashboard/PinnedTelemetryWidgets.vue'
import { translate } from '~/composables/useAppI18n'

const stationStore = vi.hoisted(() => ({ kpis: {} as Record<string, unknown>, live: {} as Record<string, unknown> }))
vi.mock('~/composables/useStationTelemetry', async (importOriginal) => {
  const { ref } = await import('vue')
  const actual = await importOriginal<Record<string, unknown>>()
  return {
    ...actual,
    useStationTelemetry: () => ({
      stationKpis: ref(stationStore.kpis),
      stationOscillations: ref(stationStore.live),
      getStationKpi: (id: string) => stationStore.kpis[id] ?? null,
      getStationOscillation: (id: string) => stationStore.live[id] ?? null
    })
  }
})

/**
 * Pinned telemetry (TODO "Pinned telemetry"): a measurement is pinned on the telemetry page's live cards and shown on
 * the overview with the station's current value (null = "No data"), never the value it had when it was pinned.
 */
const kpi = (over: Partial<StationTelemetryKpi> = {}): StationTelemetryKpi => ({
  stationId: 'st-1', handle: 'L01-OP10', name: 'OP10', lineId: 'L01', lineName: 'Line 1',
  oee: null, availability: null, performance: null, quality: null, yield: null, partsPerHour: null, targetPartsPerHour: null,
  cycleTimeSeconds: null, targetCycleTimeSeconds: null, totalPartsProduced: null, scrapParts: null,
  vibrationMmS: 2.2, spindleRpm: null, cycleTimeMs: 24000, powerKw: null, temperatureC: 41.5, frequencyHz: null,
  operationalStatus: 'RUNNING', activeTicketCount: 0, criticalTicketCount: 0, hasSlaBreach: false,
  lastTelemetryAt: '2026-11-22T10:00:00Z', ...over
})
const live = (over: Partial<StationOscillationData> = {}): StationOscillationData => ({
  stationId: 'st-1', handle: 'L01-OP10', vibrationMmS: 3.4, spindleRpm: null, cycleTimeMs: null, powerKw: null, temperatureC: null, frequencyHz: null,
  timestamp: Date.parse('2026-11-22T10:00:05Z'), history: [], ...over
})

describe('pinned reading', () => {
  it('takes a newer live sample, else the snapshot; the stream key spindleTempC reads temperatureC', () => {
    expect(pinnedReading('vibrationMmS', kpi(), live())).toMatchObject({ value: 3.4, source: 'live' })
    expect(pinnedReading('vibrationMmS', kpi(), live({ timestamp: Date.parse('2026-11-22T09:59:00Z') }))).toMatchObject({ value: 2.2, source: 'snapshot' })
    expect(pinnedReading('spindleTempC', kpi(), null)).toMatchObject({ value: 41.5, source: 'snapshot', at: Date.parse('2026-11-22T10:00:00Z') })
  })

  it('never invents a value: unreported, cleared, unknown metric or station are null', () => {
    expect(pinnedReading('powerKw', kpi(), null).value).toBeNull()
    expect(pinnedReading('cycleTimeMs', kpi(), live()).value).toBeNull() // the live sample cleared it
    expect(pinnedReading('oee', kpi(), null)).toEqual({ value: null, at: null, source: 'none' })
    expect(pinnedReading('vibrationMmS', null, null)).toEqual({ value: null, at: null, source: 'none' })
    expect(formatPinnedValue('vibrationMmS', null)).toBe('No data')
    expect(formatPinnedValue('vibrationMmS', 0)).toBe('0.00')
  })
})

describe('pin storage', () => {
  beforeEach(() => localStorage.clear())

  it('keeps only what is pinned and drops entries that are not pins', () => {
    localStorage.setItem('heimdall_pinned_telemetry_widgets', JSON.stringify([
      { id: 'pin-st-1-vibrationMmS', machineId: 'st-1', machineName: 'OP10', metricKey: 'vibrationMmS', metricName: 'Vibration RMS', unit: 'mm/s', currentValue: 9.9, status: 'critical', pinnedAt: '2026-11-01T00:00:00Z' },
      { machineName: 'no id' },
      'junk'
    ]))
    const pins = useTelemetryMetrics().getPinnedWidgets()
    expect(pins).toEqual([{ id: 'pin-st-1-vibrationMmS', machineId: 'st-1', machineName: 'OP10', metricKey: 'vibrationMmS', metricName: 'Vibration RMS', unit: 'mm/s', pinnedAt: '2026-11-01T00:00:00Z' }])
    localStorage.setItem('heimdall_pinned_telemetry_widgets', '{"not":"a list"}')
    expect(useTelemetryMetrics().getPinnedWidgets()).toEqual([])
  })
})

describe('pin action on the live cards', () => {
  const stubs = { Badge: { template: '<span><slot /></span>' } }
  beforeEach(() => localStorage.clear())

  it('pins and unpins a measurement of the shown station', async () => {
    const changed = vi.fn()
    window.addEventListener('heimdall:pinned-telemetry-changed', changed)
    const stream = useTelemetryStream({ target: 'st-1' })
    const wrapper = mount(LiveTelemetryGrid, { props: { stream, stationName: 'OP10', stationId: 'st-1' }, global: { stubs } })
    await nextTick()
    const buttons = wrapper.findAll('[data-testid="metric-pin"]')
    expect(buttons).toHaveLength(6)
    expect(buttons[1]!.attributes('aria-label')).toBe('Pin Vibration RMS to the overview')

    await buttons[1]!.trigger('click')
    await nextTick()
    expect(useTelemetryMetrics().getPinnedWidgets()).toMatchObject([{ machineId: 'st-1', machineName: 'OP10', metricKey: 'vibrationMmS', metricName: 'Vibration RMS', unit: 'mm/s' }])
    expect(wrapper.findAll('[data-testid="metric-pin"]')[1]!.attributes('aria-pressed')).toBe('true')

    await wrapper.findAll('[data-testid="metric-pin"]')[1]!.trigger('click')
    expect(useTelemetryMetrics().getPinnedWidgets()).toEqual([])
    expect(changed).toHaveBeenCalledTimes(2)
    window.removeEventListener('heimdall:pinned-telemetry-changed', changed)
    wrapper.unmount()
  })

  it('offers no pin without a station', () => {
    const stream = useTelemetryStream({ target: 'st-1' })
    const wrapper = mount(LiveTelemetryGrid, { props: { stream, stationName: 'OP10' }, global: { stubs } })
    expect(wrapper.find('[data-testid="metric-pin"]').exists()).toBe(false)
    wrapper.unmount()
  })
})

describe('overview section', () => {
  const page = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/overview.vue'), 'utf8')
  it('is always there: the pinned tiles, else an empty state that says how to pin', () => {
    expect(page).toContain('<PinnedTelemetryWidgets v-if="pinnedTelemetry.length > 0"')
    expect(page).toMatch(/data-testid="pinned-empty"[\s\S]*dashboard\.pinned\.emptyAfter/)
    expect(translate('en', 'dashboard.pinned.emptyAfter')).toContain('use the pin on a measurement')
    expect(page).not.toContain('currentValue')
  })
})

describe('PinnedTelemetryWidgets', () => {
  it('shows the current value, "No data" for an unreported one, and unpins', async () => {
    stationStore.kpis = { 'st-1': kpi() }
    stationStore.live = {}
    const pins = [
      { id: 'pin-st-1-vibrationMmS', machineId: 'st-1', machineName: 'OP10', metricKey: 'vibrationMmS', metricName: 'Vibration RMS', unit: 'mm/s', pinnedAt: '' },
      { id: 'pin-st-1-powerKw', machineId: 'st-1', machineName: 'OP10', metricKey: 'powerKw', metricName: 'Active Power', unit: 'kW', pinnedAt: '' },
      { id: 'pin-gone-powerKw', machineId: 'gone', machineName: 'Removed', metricKey: 'powerKw', metricName: 'Active Power', unit: 'kW', pinnedAt: '' }
    ]
    const wrapper = mount(PinnedTelemetryWidgets, { props: { pins }, global: { stubs: { NuxtLink: { props: ['to'], template: '<a><slot /></a>' } } } })
    const values = wrapper.findAll('[data-testid="pinned-value"]').map(v => v.text())
    expect(values).toEqual(['2.20 mm/s', 'No data', 'No data'])
    expect(wrapper.findAll('[data-testid="pinned-as-of"]')[2]!.text()).toBe('The station has not reported telemetry.')
    await wrapper.findAll('[data-testid="pinned-unpin"]')[0]!.trigger('click')
    expect(wrapper.emitted('unpin')).toEqual([['pin-st-1-vibrationMmS']])
    wrapper.unmount()
  })
})
