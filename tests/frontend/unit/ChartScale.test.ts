import { describe, it, expect } from 'vitest'
import {
  countScale, decimateMinMax, limitTicks, tickCountForHeight, formatTick, formatTimeSpan, formatValue, lineScale, linearFit, meanOf, medianInterval,
  nearestIndex, niceScale, niceStep, scaleLinear, sparklineDomain, splitAtGaps, timeTickLabels, timeTicks, utcOffsetLabel
} from '~/utils/chartScale'

const MIN = 60_000
const HOUR = 60 * MIN

describe('numeric axes', () => {
  it('uses 1 / 2 / 5 steps', () => {
    expect(niceStep(100, 4)).toBe(50)
    expect(niceStep(7, 4)).toBe(2)
    expect(niceStep(0.3, 3)).toBe(0.1)
    expect(niceStep(0)).toBe(1)
  })

  it('encloses the data in round ticks and survives a flat series', () => {
    expect(niceScale(3, 97).ticks).toEqual([0, 50, 100])
    expect(niceScale(0.91, 1.12).ticks).toEqual([0.9, 1, 1.1, 1.2])
    expect(niceScale(0.91, 1.12, 8).ticks).toEqual([0.9, 0.95, 1, 1.05, 1.1, 1.15])
    const flat = niceScale(50, 50)
    expect(flat.min).toBeLessThan(50)
    expect(flat.max).toBeGreaterThan(50)
  })

  it('pads a line axis without inventing negative or over-100 values', () => {
    const cycle = lineScale([16900, 17100, 17050])
    expect(cycle.min).toBeLessThanOrEqual(16900)
    expect(cycle.min).toBeGreaterThan(16000)
    expect(cycle.max).toBeGreaterThanOrEqual(17100)
    expect(lineScale([0, 5, 12]).min).toBe(0)
    expect(lineScale([-4, 5]).min).toBeLessThan(-4)
    const percent = lineScale([96.5, 99.8], { floor: 0, ceiling: 100 })
    expect(percent.max).toBeLessThanOrEqual(100)
    expect(percent.ticks.every(t => t <= 100)).toBe(true)
    expect(lineScale([]).ticks.length).toBeGreaterThan(1)
  })

  it('gives a count axis whole-number ticks from zero without repeats', () => {
    expect(countScale(1).ticks).toEqual([0, 1])
    expect(countScale(5).ticks).toEqual([0, 2, 4, 6])
    expect(countScale(178).ticks).toEqual([0, 100, 200])
    expect(countScale(0).ticks).toEqual([0, 1])
    for (const max of [1, 2, 3, 5, 7, 36, 92, 178, 1500]) {
      const scale = countScale(max)
      expect(scale.min).toBe(0)
      expect(scale.max).toBeGreaterThanOrEqual(max)
      expect(scale.ticks.every(Number.isInteger)).toBe(true)
      expect(new Set(scale.ticks).size).toBe(scale.ticks.length)
    }
  })

  it('maps linearly and puts a collapsed domain mid-range', () => {
    expect(scaleLinear(0, 10, 0, 100)(2.5)).toBe(25)
    expect(scaleLinear(0, 10, 100, 0)(2.5)).toBe(75)
    expect(scaleLinear(5, 5, 0, 100)(5)).toBe(50)
  })

  it('formats ticks in one style per axis and values with about four digits', () => {
    expect(formatTick(0.95, niceScale(0.91, 1.12, 8))).toBe('0.95')
    expect(formatTick(1, niceScale(0.91, 1.12, 8))).toBe('1.00')
    expect(formatTick(1, niceScale(0.91, 1.12))).toBe('1.0')
    expect(formatTick(1500, niceScale(0, 3000))).toBe('1,500')
    expect(formatTick(15000, niceScale(0, 20000))).toBe('15K')
    expect(formatValue(17036.317)).toBe('17,036')
    expect(formatValue(50.012)).toBe('50.01')
    expect(formatValue(0.9912)).toBe('0.991')
    expect(formatValue(null)).toBe('—')
  })

  it('keeps a sparkline from blowing up noise', () => {
    const [lo, hi] = sparklineDomain(50.00, 50.02)
    expect(hi - lo).toBeCloseTo(1.0002, 3)
    expect(sparklineDomain(10, 30)).toEqual([10, 30])
    const [zLo, zHi] = sparklineDomain(0, 0)
    expect(zHi).toBeGreaterThan(zLo)
  })

  it('averages only what was reported', () => {
    expect(meanOf([10, null, 30, undefined, NaN])).toEqual({ value: 20, n: 2 })
    expect(meanOf([null, undefined])).toEqual({ value: null, n: 0 })
  })
})


describe('time axis', () => {
  const t0 = Date.UTC(2026, 10, 15, 16, 31)

  it('puts ticks on round local clock times', () => {
    const axis = timeTicks(t0, t0 + 8 * HOUR, 6, 0)
    expect(axis.step).toBe(2 * HOUR)
    expect(axis.ticks.map(t => new Date(t).toISOString().slice(11, 16))).toEqual(['18:00', '20:00', '22:00', '00:00'])
    // UTC+5:30: two-hour ticks fall on local even hours, i.e. xx:30 UTC.
    const india = timeTicks(t0, t0 + 8 * HOUR, 6, 330)
    expect(india.ticks.every(t => new Date(t).getUTCMinutes() === 30)).toBe(true)
    expect(timeTicks(t0, t0, 6, 0).ticks).toEqual([])
  })

  it('labels the date where the day changes', () => {
    const labels = timeTickLabels(timeTicks(t0, t0 + 8 * HOUR, 6, 0), 'en-US', 'UTC')
    expect(labels.map(l => l.label)).toEqual(['18:00', '20:00', '22:00', '00:00'])
    expect(labels.map(l => l.date)).toEqual(['Nov 15', null, null, 'Nov 16'])
    const days = timeTickLabels(timeTicks(t0, t0 + 7 * 24 * HOUR, 6, 0), 'en-US', 'UTC')
    expect(days[0]!.label).toBe('Nov 17')
    expect(days.every(l => l.date === null)).toBe(true)
  })

  it('names the zone and spans of time', () => {
    expect(utcOffsetLabel(0)).toBe('UTC')
    expect(utcOffsetLabel(60)).toBe('UTC+1')
    expect(utcOffsetLabel(-330)).toBe('UTC-5:30')
    expect(formatTimeSpan(45_000)).toBe('45 s')
    expect(formatTimeSpan(118_000)).toBe('2 min')
    expect(formatTimeSpan(8 * HOUR)).toBe('8 h')
    expect(formatTimeSpan(67 * HOUR)).toBe('2.8 d')
  })
})


describe('series shape', () => {
  it('breaks a line where samples are missing', () => {
    const times = [0, 1, 2, 3, 20, 21, 50].map(m => m * MIN)
    expect(medianInterval(times)).toBe(MIN)
    expect(splitAtGaps(times, 2.5 * MIN)).toEqual([[0, 3], [4, 5], [6, 6]])
    expect(splitAtGaps([], MIN)).toEqual([])
    expect(medianInterval([5])).toBeNull()
  })

  it('keeps peaks and dips when there are more points than pixels', () => {
    const n = 5000
    const times = Array.from({ length: n }, (_, i) => i * MIN)
    const values = times.map((_, i) => (i === 1234 ? 999 : i === 4321 ? -999 : Math.sin(i / 50)))
    const picked = decimateMinMax(times, values, 0, n - 1, 100)
    expect(picked.length).toBeLessThanOrEqual(400)
    expect(picked).toContain(1234)
    expect(picked).toContain(4321)
    expect(picked[0]).toBe(0)
    expect(picked[picked.length - 1]).toBe(n - 1)
    expect([...picked].sort((a, b) => a - b)).toEqual(picked)
    expect(new Set(picked).size).toBe(picked.length)
    expect(decimateMinMax(times, values, 10, 20, 100)).toEqual([10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20])
  })

  it('finds the nearest point in time', () => {
    const times = [0, 10, 20, 100]
    expect(nearestIndex(times, -5)).toBe(0)
    expect(nearestIndex(times, 14)).toBe(1)
    expect(nearestIndex(times, 16)).toBe(2)
    expect(nearestIndex(times, 70)).toBe(3)
    expect(nearestIndex([], 5)).toBe(-1)
  })

  it('fits a line by least squares', () => {
    const fit = linearFit([0, 1, 2, 3], [1, 3, 5, 7])!
    expect(fit.slope).toBeCloseTo(2)
    expect(fit.intercept).toBeCloseTo(1)
    expect(fit.r2).toBeCloseTo(1)
    expect(linearFit([1, 1, 1], [1, 2, 3])).toBeNull()
    expect(linearFit([1], [1])).toBeNull()
  })
})

describe('ticks that fit the height', () => {
  it('gives a short plot two or three ticks and a tall one up to six', () => {
    expect(tickCountForHeight(18)).toBe(2)
    expect(tickCountForHeight(58)).toBe(2)
    expect(tickCountForHeight(80)).toBe(2)
    expect(tickCountForHeight(90)).toBe(3)
    expect(tickCountForHeight(238)).toBe(6)
    expect(tickCountForHeight(1000)).toBe(6)
    expect(tickCountForHeight(0)).toBe(2)
    expect(tickCountForHeight(Number.NaN)).toBe(2)
    expect(tickCountForHeight(200, 40)).toBe(5)
  })

  it('a 0.6-point range on a short axis rounds to whole or half steps', () => {
    // The fixed target of 5 put a tick every 0.1 or 0.2 points on a 58 px plot.
    expect(lineScale([12.1, 12.7], { target: 5 }).ticks.length).toBeGreaterThanOrEqual(5)
    const target = tickCountForHeight(58)
    const short = limitTicks(lineScale([12.1, 12.7], { target: target - 1 }), target)
    expect(short.ticks).toEqual([12, 13])
    expect(short.ticks.map(t => formatTick(t, short))).toEqual(['12', '13'])
    const three = limitTicks(lineScale([12.1, 12.7], { target: 2 }), 3)
    expect(three.ticks).toEqual([12, 12.5, 13])
    expect(three.ticks.map(t => formatTick(t, three))).toEqual(['12.0', '12.5', '13.0'])
  })

  it('limitTicks keeps every n-th tick from the lowest, evenly spaced, and leaves short axes alone', () => {
    const scale = { min: 0, max: 0.7, step: 0.1, ticks: [0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7] }
    const limited = limitTicks(scale, 3)
    expect(limited.ticks).toEqual([0, 0.4])
    expect(limited.step).toBeCloseTo(0.4)
    expect(limited.min).toBe(0)
    expect(limited.max).toBe(0.7)
    expect(limitTicks(scale, 4).ticks).toEqual([0, 0.3, 0.6])
    expect(limitTicks(scale, 8)).toBe(scale)
    expect(limitTicks(scale, 1).ticks.length).toBe(2)
  })
})
