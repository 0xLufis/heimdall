import { describe, it, expect, vi, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import TelemetryTrendVisualizer from '~/components/analytics/TelemetryTrendVisualizer.vue'
import {
  bucketSizeWord, describeFit, describeGaps, describeOutlierMethod, outlierLegend, serverFit, toChartGaps, toChartPoints,
  trendCoverageText, trendSourceDescription, trendUnitNoun
} from '~/utils/trendSeries'
import TimeSeriesChart from '~/components/charts/TimeSeriesChart.vue'

const MIN = 60_000

describe('trend series in time', () => {
  const at = (minute: number) => new Date(Date.UTC(2026, 10, 15, 12, minute)).toISOString()

  it('places points by timestamp, keeps the min / max of a bucket and drops unreadable rows', () => {
    const points = toChartPoints([
      { timestamp: at(2), value: 3, isAnomaly: true, zScore: -3.8, min: 2, max: 4, count: 60 },
      { timestamp: at(0), value: 1, min: null, max: null },
      { timestamp: 'nonsense', value: 9 },
      { timestamp: at(1), value: Number.NaN }
    ])
    expect(points.map(p => p.value)).toEqual([1, 3])
    expect(points[1]).toMatchObject({ flagged: true, note: '3.8 robust σ below the rolling median', min: 2, max: 4, count: 60 })
    expect(points[0]).not.toHaveProperty('min')
  })

  it('takes zeros as the server sent them: nothing is filtered in the browser', () => {
    // 0 is a measured value for OEE, power or throughput; where it means "no measurement" the server
    // already left those minutes out and lists them in gaps[].
    const points = toChartPoints([{ timestamp: at(0), value: 0 }, { timestamp: at(1), value: 0 }, { timestamp: at(2), value: 12 }])
    expect(points.map(p => p.value)).toEqual([0, 0, 12])
  })

  it('draws the server\'s regression: slopePerHour from interceptAt over the window', () => {
    const fit = serverFit({ slopePerHour: 0.5, slopeUnit: 's/h', linearRegressionIntercept: 30, interceptAt: at(0), windowHours: 8, changeOverWindow: 4, r2Score: 0.41 })!
    expect(fit).toEqual({ fromT: Date.parse(at(0)), fromValue: 30, toT: Date.parse(at(0)) + 8 * 3_600_000, toValue: 34, slopePerHour: 0.5, changeOverWindow: 4, r2: 0.41 })
    expect(describeFit(fit, 's')).toBe('Linear fit: +0.5 s per hour · +4 s over the window · R² 0.41')
    // changeOverWindow missing: slope x window.
    expect(serverFit({ slopePerHour: -2, linearRegressionIntercept: 10, interceptAt: at(0), windowHours: 0.5 })!.toValue).toBe(9)
    expect(describeFit(serverFit({ slopePerHour: -6, linearRegressionIntercept: 10, interceptAt: at(0), windowHours: 0.5, r2Score: 0.9 })!, 'ms'))
      .toBe('Linear fit: -0.1 ms per minute · -3 ms over the window · R² 0.90')
  })

  it('does not fit in the browser when the server sent no regression against time', () => {
    expect(serverFit(null)).toBeNull()
    // An answer with only the per-index slope (older backend) draws no line instead of a client-side fit.
    expect(serverFit({ linearRegressionIntercept: 3 } as never)).toBeNull()
    expect(serverFit({ slopePerHour: 1, linearRegressionIntercept: 3, interceptAt: at(0), windowHours: 0 })).toBeNull()
  })

  it('says what a point is: minute averages, or means of the bucket size', () => {
    const bucket = { source: 'history', aggregation: 'bucket', resolutionSeconds: 3600, bufferCapacity: 10080, bufferedSampleCount: 9000, measurementCount: 8760, points: Array.from({ length: 168 }) }
    expect(trendUnitNoun(bucket)).toBe('hourly means')
    expect(trendUnitNoun(bucket, false)).toBe('hourly mean')
    expect(trendUnitNoun({ ...bucket, resolutionSeconds: 300 })).toBe('5-minute means')
    expect(bucketSizeWord(21600)).toBe('6-hour')
    expect(bucketSizeWord(86400)).toBe('daily')
    expect(bucketSizeWord(900)).toBe('15-minute')
    expect(trendCoverageText(bucket)).toBe('168 hourly means of 8,760 measured minutes')
    expect(trendSourceDescription(bucket)).toBe("Hourly means of the stored per-minute history, with each bucket's lowest and highest minute as a band; up to 7 days are kept.")
    // A minute series is not "bucketed" even though the server calls its points an aggregation.
    expect(trendUnitNoun({ source: 'history', aggregation: 'minute', resolutionSeconds: 60 })).toBe('minute averages')
  })

  it('reads the server\'s gaps: stopped time apart from missing data', () => {
    const gaps = toChartGaps([
      { from: at(30), to: at(60), minutes: 30, reason: 'noData' },
      { from: at(5), to: at(17), minutes: 12, reason: 'stopped' },
      { from: at(70), to: at(130), minutes: 60, reason: 'stopped' },
      { from: 'x', to: at(1), reason: 'stopped' },
      { from: at(9), to: at(9), reason: 'stopped' }
    ])
    expect(gaps.map(g => [g.reason, g.minutes])).toEqual([['stopped', 12], ['noData', 30], ['stopped', 60]])
    expect(describeGaps(gaps)).toBe('2 stops (1 h 12 min) · 1 stretch without data (30 min)')
    expect(describeGaps(gaps, 250)).toBe('2 stops (1 h 12 min) · 1 stretch without data (30 min) · 3 of 250 gaps listed')
    expect(describeGaps([])).toBeNull()
    expect(toChartGaps(null)).toEqual([])
  })

  it('describes the rolling-median outlier method from outlierDetection', () => {
    const hampel = { method: 'hampel', halfWindowPoints: 30, maxNeighbourMinutes: 60, warningThreshold: 3.5, criticalThreshold: 6 }
    expect(outlierLegend(hampel)).toBe('Outlier (rolling median, > 3.5 robust σ)')
    const text = describeOutlierMethod(hampel)
    expect(text).toMatch(/median of its 30 neighbours on each side \(not further than 60 min away\)/)
    expect(text).toMatch(/more than 3\.5 robust standard deviations \(1\.4826 × MAD\) away; above 6 it is critical/)
    expect(text).not.toMatch(/window mean|z-score|2\.5/i)
    expect(outlierLegend(null)).toBe('Outlier')
  })
})


describe('TimeSeriesChart', () => {
  const t0 = Date.UTC(2026, 10, 15, 12, 0)
  const series = (minutes: number[]) => minutes.map(m => ({ t: t0 + m * MIN, value: 100 + m, flagged: m === 3 }))
  const subpaths = (d: string | undefined) => (d?.match(/M/g) ?? []).length

  it('draws one line per run of data and leaves holes open', () => {
    const wrapper = mount(TimeSeriesChart, { props: { points: series([0, 1, 2, 3, 30, 31, 32]), label: 'Cycle time', unit: 'ms', resolutionMs: MIN } })
    expect(subpaths(wrapper.find('[data-testid="chart-series"]').attributes('d'))).toBe(2)
    expect(wrapper.findAll('[data-testid="chart-outlier"]')).toHaveLength(1)
    expect(wrapper.text()).toContain('ms')
    expect(wrapper.text()).toMatch(/Times in UTC/)
    wrapper.unmount()
  })

  it('spaces points by time, not by index', () => {
    const wrapper = mount(TimeSeriesChart, { props: { points: series([0, 1, 60]), label: 'Cycle time', resolutionMs: 100 * MIN } })
    const xs = [...wrapper.find('[data-testid="chart-series"]').attributes('d')!.matchAll(/[ML]([\d.]+) /g)].map(m => Number(m[1]))
    expect(xs).toHaveLength(3)
    expect((xs[1]! - xs[0]!) * 30).toBeLessThan(xs[2]! - xs[1]!)
    wrapper.unmount()
  })

  it('shows no axis values, line or tooltip without data, and a dot for a single point', async () => {
    const empty = mount(TimeSeriesChart, { props: { points: [], label: 'Cycle time', unit: 'ms' } })
    expect(empty.find('[data-testid="chart-series"]').exists()).toBe(false)
    expect(empty.findAll('text')).toHaveLength(0)
    expect(empty.find('svg').attributes('aria-label')).toBe('Cycle time: no data.')
    empty.unmount()

    const one = mount(TimeSeriesChart, { props: { points: series([5]), label: 'Cycle time', unit: 'ms' } })
    expect(one.findAll('circle')).toHaveLength(1)
    await one.find('svg').trigger('keydown', { key: 'ArrowRight' })
    expect(one.find('[data-testid="chart-tooltip"]').text()).toContain('105')
    one.unmount()
  })

  it('reads out every series at the keyboard-selected time', async () => {
    const points = series([0, 1, 2, 3])
    const wrapper = mount(TimeSeriesChart, {
      props: {
        points, label: 'Cycle time', unit: 'ms', resolutionMs: MIN,
        movingAverage: [100, 100.5, 101, 101.5], bandUpper: [110, 110, 110, 110], bandLower: [90, 90, 90, 90],
        fit: { fromT: points[0]!.t, fromValue: 100, toT: points[3]!.t, toValue: 103 }, reference: 102
      }
    })
    expect(wrapper.find('[data-testid="chart-average"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="chart-band"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="chart-fit"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('Target 102 ms')
    await wrapper.find('svg').trigger('keydown', { key: 'End' })
    const tip = wrapper.find('[data-testid="chart-tooltip"]').text()
    expect(tip).toContain('103')
    expect(tip).toContain('101.5')
    expect(tip).toContain('90 – 110')
    expect(tip).toContain('Outlier')
    await wrapper.find('svg').trigger('keydown', { key: 'Escape' })
    expect(wrapper.find('[data-testid="chart-tooltip"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('draws thousands of points with a bounded path', () => {
    const points = Array.from({ length: 10_000 }, (_, i) => ({ t: t0 + i * MIN, value: Math.sin(i / 100) * 50 + 100 }))
    const wrapper = mount(TimeSeriesChart, { props: { points, label: 'Cycle time', resolutionMs: MIN } })
    expect(subpaths(wrapper.find('[data-testid="chart-series"]').attributes('d')!.replace(/M/, 'M'))).toBe(1)
    expect((wrapper.find('[data-testid="chart-series"]').attributes('d')!.match(/L/g) ?? []).length).toBeLessThan(4000)
    expect(wrapper.findAll('circle')).toHaveLength(0)
    wrapper.unmount()
  })

  it('draws the min / max of bucketed points as a band behind the mean line', async () => {
    const points = [0, 60, 120, 180].map((m, i) => ({ t: t0 + m * MIN, value: 30 + i, min: 28 + i, max: 33 + i, count: 60 }))
    const wrapper = mount(TimeSeriesChart, { props: { points, label: 'Cycle time', unit: 's', resolutionMs: 60 * MIN, rangeBand: true, rangeLabel: 'Lowest – highest minute' } })
    const band = wrapper.get('[data-testid="chart-range"]')
    expect(band.attributes('d')).toMatch(/^M.*Z$/)
    // The band is painted before the line (behind it).
    const order = wrapper.findAll('[data-testid="chart-range"], [data-testid="chart-series"]').map(e => e.attributes('data-testid'))
    expect(order).toEqual(['chart-range', 'chart-series'])
    await wrapper.find('svg').trigger('keydown', { key: 'Home' })
    expect(wrapper.get('[data-testid="chart-tooltip-range"]').text()).toMatch(/Lowest – highest minute \(60 min\)\s*28 – 33/)
    wrapper.unmount()

    // Without min / max on every point (raw samples) no band is drawn.
    const raw = mount(TimeSeriesChart, { props: { points: series([0, 1, 2]), label: 'Cycle time', rangeBand: true } })
    expect(raw.find('[data-testid="chart-range"]').exists()).toBe(false)
    raw.unmount()
  })

  it('breaks the line at a named gap and marks stopped time apart from missing data', () => {
    const points = series([0, 1, 2, 3, 4, 5, 6, 7, 8, 9])
    const gaps = [
      { from: t0 + 2 * MIN + 1, to: t0 + 3 * MIN, reason: 'stopped' as const },
      { from: t0 + 6 * MIN + 1, to: t0 + 7 * MIN, reason: 'noData' as const }
    ]
    // Spaced evenly (one per minute), so only the named gaps can break the line.
    const wrapper = mount(TimeSeriesChart, { props: { points, label: 'Cycle time', unit: 's', resolutionMs: MIN / 2, gaps } })
    expect(subpaths(wrapper.get('[data-testid="chart-series"]').attributes('d'))).toBe(3)
    const marks = wrapper.findAll('[data-testid="chart-gap"]')
    expect(marks.map(m => m.attributes('data-reason'))).toEqual(['stopped', 'noData'])
    expect(marks[0]!.attributes('fill')).toBe('currentColor')
    expect(marks[1]!.attributes('fill')).toMatch(/^url\(#.*-hatch\)$/)
    expect(marks[0]!.find('title').text()).toMatch(/^Stopped \(no measurement\): /)
    expect(marks[1]!.find('title').text()).toMatch(/^No data stored: /)
    wrapper.unmount()

    // A stop shorter than one point spacing (inside an hourly bucket) is marked but does not cut the mean line.
    const hourly = [0, 60, 120].map(m => ({ t: t0 + m * MIN, value: 30 }))
    const short = mount(TimeSeriesChart, { props: { points: hourly, label: 'Cycle time', resolutionMs: 60 * MIN, gaps: [{ from: t0 + 70 * MIN, to: t0 + 75 * MIN, reason: 'stopped' as const }] } })
    expect(subpaths(short.get('[data-testid="chart-series"]').attributes('d'))).toBe(1)
    expect(short.findAll('[data-testid="chart-gap"]')).toHaveLength(1)
    short.unmount()
  })

  it('a small chart carries two or three y ticks, not eight overlapping ones', () => {
    // CPU load hovering within 0.6 points, as on the client PC page.
    const points = Array.from({ length: 30 }, (_, i) => ({ t: t0 + i * MIN, value: 12.1 + (i % 7) * 0.1 }))
    const yLabels = (height: number) => {
      const wrapper = mount(TimeSeriesChart, { props: { points, label: 'CPU load', unit: '%', height, resolutionMs: MIN } })
      const labels = wrapper.findAll('svg g text').map(t => t.text()).filter(t => /^-?\d+(\.\d+)?$/.test(t))
      wrapper.unmount()
      return labels
    }
    const small = yLabels(120)
    expect(small.length).toBeGreaterThanOrEqual(2)
    expect(small.length).toBeLessThanOrEqual(3)
    expect(new Set(small).size).toBe(small.length)
    expect(yLabels(80).length).toBeLessThanOrEqual(3)
    expect(yLabels(300).length).toBeGreaterThanOrEqual(4)
  })
})

describe('TelemetryTrendVisualizer on the trends API', () => {
  afterEach(() => vi.unstubAllGlobals())
  const hour = (h: number) => new Date(Date.UTC(2026, 10, 9 + Math.floor(h / 24), h % 24)).toISOString()
  const hours = Array.from({ length: 48 }, (_, i) => i).filter(h => h < 20 || h >= 26)
  const answer = {
    machineId: 'm-1', metricKey: 'cycle_time_s', metricName: 'Cycle time', unit: 's', nominalValue: 30, upperTolerance: null, lowerTolerance: null,
    source: 'history', aggregation: 'bucket', resolutionSeconds: 3600, requestedResolution: 'auto', bufferCapacity: 10080, bufferedSampleCount: 2500, measurementCount: 2400,
    zeroMeansNoMeasurement: true, excludedPointCount: 360,
    points: hours.map(h => ({ timestamp: hour(h), value: 30 + h * 0.05, min: 29, max: 32 + h * 0.05, count: 60, isAnomaly: h === 30, zScore: h === 30 ? 4.2 : 0 })),
    gaps: [{ from: hour(20), to: hour(26), minutes: 360, reason: 'stopped' }, { from: hour(40), to: new Date(Date.parse(hour(40)) + 20 * 60_000).toISOString(), minutes: 20, reason: 'noData' }],
    gapCount: 2,
    detectedAnomalies: [{ timestamp: hour(30), metric: 'cycle_time_s', value: 44.1, expectedValue: 31.4, zScore: 4.2, severity: 'Warning', description: '' }],
    detectedAnomalyCount: 7,
    outlierDetection: { method: 'hampel', halfWindowPoints: 30, maxNeighbourMinutes: 60, warningThreshold: 3.5, criticalThreshold: 6 },
    statisticalTrends: {
      linearRegressionSlope: 0.05, linearRegressionIntercept: 30, r2Score: 0.62, slopePerHour: 0.05, slopeUnit: 's/h', interceptAt: hour(0), windowHours: 47, changeOverWindow: 2.35,
      robustSigma: 0.4, movingAverageWindow: 5, movingAverages: [], upperStdDevCorridor: [], lowerStdDevCorridor: [], trendDirection: 'DriftingUp'
    },
    availableMetrics: [{ key: 'cycle_time_s', name: 'Cycle time', unit: 's', sampleCount: 2500, zeroMeansNoMeasurement: true }, { key: 'oee_pct', name: 'OEE', unit: '%', sampleCount: 2500 }]
  }

  it('asks for the one cycle-time metric and draws the server\'s fit, band, gaps and outlier method', async () => {
    const fetchMock = vi.fn((url: string) => Promise.resolve(url === '/api/machines' ? [{ id: 'm-1', name: 'OP100' }] : answer))
    vi.stubGlobal('$fetch', fetchMock)
    const wrapper = mount(TelemetryTrendVisualizer, { props: { initialMachineId: 'm-1' }, attachTo: document.body })
    await flushPromises()
    await flushPromises()

    const request = fetchMock.mock.calls.find(([url]) => url === '/api/v1/analytics/trends')! as unknown as [string, { params: Record<string, string> }]
    expect(request[1].params.metric).toBe('cycle_time_s')
    const text = wrapper.text()
    // What a point is, from aggregation / resolutionSeconds.
    expect(text).toContain('Cycle time (hourly means)')
    expect(text).toContain('Hourly means of the stored per-minute history')
    expect(wrapper.get('[data-testid="trend-coverage"]').text()).toBe('42 hourly means of 2,400 measured minutes')
    // The fit is the server's: slopePerHour and changeOverWindow, not a client-side regression.
    expect(wrapper.get('[data-testid="trend-fit"]').text()).toBe('Linear fit: +0.05 s per hour · +2.35 s over the window · R² 0.62')
    expect(wrapper.find('[data-testid="chart-fit"]').exists()).toBe(true)
    // Bucket min / max as a band, stopped and missing stretches marked apart.
    expect(wrapper.find('[data-testid="chart-range"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="trend-legend-range"]').exists()).toBe(true)
    expect(wrapper.findAll('[data-testid="chart-gap"]').map(g => g.attributes('data-reason'))).toEqual(['stopped', 'noData'])
    expect(wrapper.get('[data-testid="trend-legend-stopped"]').text()).toBe('Stopped (no measurement)')
    expect(wrapper.get('[data-testid="trend-legend-nodata"]').text()).toBe('No data stored')
    expect(wrapper.get('[data-testid="trend-gaps"]').text()).toBe('1 stop (6 h) · 1 stretch without data (20 min)')
    // Outliers: the rolling-median method and the server's total, not the listed few.
    expect(wrapper.get('[data-testid="trend-legend-outlier"]').text()).toBe('Outlier (rolling median, > 3.5 robust σ)')
    expect(wrapper.get('[data-testid="trend-outlier-count"]').text()).toBe('7 in 2,400 measured minutes')
    expect(wrapper.get('[data-testid="trend-outlier-method"]').text()).toMatch(/median of its 30 neighbours/)
    expect(wrapper.get('[data-testid="trend-outliers"]').text()).toMatch(/44\.1 s, 4\.2 robust σ above the rolling median of 31\.4 s/)
    expect(wrapper.get('[data-testid="trend-excluded"]').text()).toMatch(/^360 stored minutes report 0/)
    expect(text).not.toMatch(/\|z\| > 2\.5|window mean/)
    // One cycle-time tab.
    expect(wrapper.findAll('button').filter(b => /Cycle time/.test(b.text()))).toHaveLength(1)
    wrapper.unmount()
  })

  it('a minute series has no bucket band and no gap legend', async () => {
    const minute = { ...answer, aggregation: 'minute', resolutionSeconds: 60, gaps: [], gapCount: 0, excludedPointCount: 0, points: answer.points.map(p => ({ ...p, count: null })) }
    vi.stubGlobal('$fetch', vi.fn((url: string) => Promise.resolve(url === '/api/machines' ? [{ id: 'm-1', name: 'OP100' }] : minute)))
    const wrapper = mount(TelemetryTrendVisualizer, { props: { initialMachineId: 'm-1' } })
    await flushPromises()
    await flushPromises()
    expect(wrapper.text()).toContain('Cycle time (minute averages)')
    expect(wrapper.find('[data-testid="chart-range"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="trend-legend-stopped"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="trend-gaps"]').exists()).toBe(false)
    wrapper.unmount()
  })
})
