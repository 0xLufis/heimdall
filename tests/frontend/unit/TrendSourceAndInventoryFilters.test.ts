import { describe, it, expect } from 'vitest'
import { trendCoverageText, trendRanges, rangeForSource, trendUnitNoun, trendSourceDescription } from '~/utils/trendSeries'
import { serverInventoryFilterParam } from '~/utils/search/searchSources'

const tag = (key: string, value: string) => ({ id: `${key}-${value}`, key, value, removable: true } as any)

describe('trend series source', () => {
  const history = { source: 'history', resolutionSeconds: 60, bufferCapacity: 10080, bufferedSampleCount: 480, bufferedFrom: '2026-11-13T00:00:00Z', bufferedTo: '2026-11-13T08:00:00Z', points: new Array(60) }
  const buffer = { source: 'buffer', resolutionSeconds: null, bufferCapacity: 200, bufferedSampleCount: 150, points: new Array(40) }

  it('reads history counts as minutes and offers hour / day windows', () => {
    expect(trendUnitNoun(history)).toBe('minute averages')
    expect(trendCoverageText(history)).toMatch(/^60 of 480 minute averages shown · history covers /)
    expect(trendRanges(history).map(r => r.key)).toEqual(['1h', '8h', '24h', '7d'])
    expect(trendSourceDescription(history)).toBe('Per-minute averages from the stored telemetry history (60 s resolution), up to 7 days.')
  })

  it('keeps the buffer wording and short windows without the history store', () => {
    expect(trendUnitNoun(buffer)).toBe('samples')
    expect(trendCoverageText(buffer)).toBe('40 of 150 buffered samples shown')
    expect(trendRanges(buffer).map(r => r.key)).toEqual(['5m', '15m', 'all'])
    expect(trendCoverageText({ bufferedSampleCount: 0 })).toBeNull()
  })

  it('moves a range the source does not offer to its default', () => {
    expect(rangeForSource('8h', buffer)).toBe('all')
    expect(rangeForSource('5m', history)).toBe('8h')
    expect(rangeForSource('24h', history)).toBe('24h')
  })
})

describe('global search inventory filters', () => {
  it('builds the backend filters= value: OR within a key, AND across keys', () => {
    expect(serverInventoryFilterParam([tag('mfr', 'Siemens'), tag('manufacturer', 'Festo'), tag('type', 'HardwareComponent'), tag('status', 'InStorage')]))
      .toBe('manufacturer:Siemens|Festo,itemType:HardwareComponent,status:InStorage')
    expect(serverInventoryFilterParam([tag('condition', 'New'), tag('condition', 'New')])).toBe('condition:New')
  })

  it('strips separators and leaves keys the backend cannot filter on to the inventory search', () => {
    expect(serverInventoryFilterParam([tag('manufacturer', 'A,B|C:D')])).toBe('manufacturer:A B C D')
    expect(serverInventoryFilterParam([tag('manufacturer', 'Siemens'), tag('location', 'Rack')])).toBeNull()
    expect(serverInventoryFilterParam([])).toBeNull()
  })
})
