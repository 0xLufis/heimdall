import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { describeFit, timeFit, toChartPoints } from '~/utils/trendSeries'
import TimeSeriesChart from '~/components/charts/TimeSeriesChart.vue'

const MIN = 60_000

describe('trend series in time', () => {
  const at = (minute: number) => new Date(Date.UTC(2026, 10, 15, 12, minute)).toISOString()

  it('places points by timestamp and drops unreadable rows', () => {
    const points = toChartPoints([
      { timestamp: at(2), value: 3, isAnomaly: true, zScore: -3.8 },
      { timestamp: at(0), value: 1 },
      { timestamp: 'nonsense', value: 9 },
      { timestamp: at(1), value: Number.NaN }
    ])
    expect(points.map(p => p.value)).toEqual([1, 3])
    expect(points[1]).toMatchObject({ flagged: true, note: '-3.8σ from the window mean' })
  })

  it('fits against time, so a hole in the data does not change the slope', () => {
    // 10 units per hour, sampled every minute for 10 minutes, then again 5 hours later.
    const rows = [...Array.from({ length: 10 }, (_, i) => i), 300, 301].map(m => ({ timestamp: at(m), value: (m / 60) * 10 }))
    const fit = timeFit(toChartPoints(rows))!
    expect(fit.slopePerHour).toBeCloseTo(10)
    expect(fit.r2).toBeCloseTo(1)
    expect(fit.toValue).toBeCloseTo(50.17, 1)
    expect(describeFit(fit, 'ms')).toBe('Linear fit: +10 ms per hour · R² 1.00')
    expect(timeFit(toChartPoints(rows.slice(0, 2)))).toBeNull()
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
})
