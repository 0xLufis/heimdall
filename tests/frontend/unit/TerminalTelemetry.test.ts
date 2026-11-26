import { describe, it, expect } from 'vitest'
import {
  emptyTerminalTelemetry,
  formatTelemetryValue,
  mergeStreamTelemetry,
  parseTerminalTelemetry,
  terminalStateDisplay,
  terminalTelemetryFreshness,
  TERMINAL_NO_DATA
} from '~/utils/terminalTelemetry'
import { useTelemetryStream } from '~/composables/useTelemetryStream'
import type { MaintenanceEvent } from '~/types/maintenance'

// The kiosk shows the station's real telemetry (backend kiosk station view, live stream); a value the
// station did not report is "No data", never a generated or plausible number (review terminal-03, -19).

const SNAPSHOT = {
  state: 'RUNNING', lastDataAt: '2026-11-17T08:05:00Z', cycleTimeMs: 1180.4, spindleRpm: 0, temperatureC: null,
  vibrationMmS: 0.8, powerKw: 3.2, totalPartsProduced: 4211, scrapParts: 0, oee: 0.81
}

describe('kiosk telemetry: parsing the backend snapshot', () => {
  it('keeps the contract fields as sent and turns missing, null or non-numeric values into null', () => {
    expect(parseTerminalTelemetry(SNAPSHOT)).toEqual(SNAPSHOT)
    expect(parseTerminalTelemetry({ state: 'stale', cycleTimeMs: '12', spindleRpm: Number.NaN, TemperatureC: 41.5 })).toEqual({
      ...emptyTerminalTelemetry(), state: 'STALE', temperatureC: 41.5
    })
    for (const raw of [null, undefined, 'RUNNING', 42, []]) expect(parseTerminalTelemetry(raw)).toBeNull()
    expect(Object.values(emptyTerminalTelemetry()).every(v => v === null)).toBe(true)
  })

  it('formats a reading, shows 0 as 0 and a missing one as No data', () => {
    expect(formatTelemetryValue(0)).toBe('0')
    expect(formatTelemetryValue(1180.44, 1)).toBe('1,180.4')
    expect(formatTelemetryValue(0.84, 2)).toBe('0.84')
    expect(formatTelemetryValue(4211, 0)).toBe('4,211')
    for (const value of [null, undefined, Number.NaN, Number.POSITIVE_INFINITY]) expect(formatTelemetryValue(value)).toBe(TERMINAL_NO_DATA)
  })

  it('names the reported state and says No data when nothing was reported', () => {
    expect(terminalStateDisplay('running')).toEqual({ label: 'RUNNING', tone: 'ok' })
    expect(terminalStateDisplay('FAULTED').tone).toBe('bad')
    expect(terminalStateDisplay('STALE')).toEqual({ label: 'STALE', tone: 'neutral' })
    expect(terminalStateDisplay(null)).toEqual({ label: 'No data', tone: 'neutral' })
    expect(terminalStateDisplay('NO_DATA')).toEqual({ label: 'No data', tone: 'neutral' })
  })

  it('says when the values are the last ones (STALE, OFFLINE) and when there is no data', () => {
    const stale = terminalTelemetryFreshness({ ...SNAPSHOT, state: 'STALE' })
    expect(stale.stale).toBe(true)
    expect(stale.text).toMatch(/^Last value at \d{4}-\d{2}-\d{2} \d{2}:\d{2}$/)
    expect(terminalTelemetryFreshness({ ...SNAPSHOT, state: 'OFFLINE', lastDataAt: null })).toEqual({ stale: true, text: 'Last value at an unknown time' })
    expect(terminalTelemetryFreshness(null)).toEqual({ stale: false, text: 'No data' })
    expect(terminalTelemetryFreshness({ ...emptyTerminalTelemetry(), state: 'NO_DATA' })).toEqual({ stale: false, text: 'No data' })
    expect(terminalTelemetryFreshness(SNAPSHOT).stale).toBe(false)
    expect(terminalTelemetryFreshness(SNAPSHOT).text).toMatch(/^Data at /)
  })
})

describe('kiosk telemetry: the live stream on top of the snapshot', () => {
  const quietValues = { cycleTimeMs: null, vibrationMmS: null, spindleTempC: null, spindleRpm: null, powerKw: null }
  const now = new Date().toISOString()

  it('takes a reported 0 from the stream and leaves values the stream never reported alone', () => {
    const merged = mergeStreamTelemetry({ ...SNAPSHOT, cycleTimeMs: 1200 }, {
      values: { ...quietValues, cycleTimeMs: 0, spindleTempC: 0 }, plcState: 'OFFLINE', live: true, lastSampleAt: now
    })
    expect(merged.cycleTimeMs).toBe(0)
    expect(merged.temperatureC).toBe(0)
    expect(merged.vibrationMmS).toBe(SNAPSHOT.vibrationMmS)
    // 'OFFLINE' is the stream's placeholder until it reports a state: the snapshot's state stays.
    expect(merged.state).toBe('RUNNING')
  })

  it('takes a state the stream reported', () => {
    expect(mergeStreamTelemetry(SNAPSHOT, { values: quietValues, plcState: 'FAULTED', live: true, lastSampleAt: now }).state).toBe('FAULTED')
  })

  it('a stream that has reported nothing, or has gone quiet, does not cover the snapshot', () => {
    expect(mergeStreamTelemetry(SNAPSHOT, { values: quietValues, plcState: 'OFFLINE', live: false, lastSampleAt: null })).toEqual(SNAPSHOT)
    expect(mergeStreamTelemetry(SNAPSHOT, { values: { ...quietValues, cycleTimeMs: 1 }, plcState: 'IDLE', live: false, lastSampleAt: '2026-11-17T07:00:00Z' })).toEqual(SNAPSHOT)
  })

  it('a value the live stream cleared is no data, not the older snapshot\'s reading (follow-up live-null-merge)', () => {
    const merged = mergeStreamTelemetry(SNAPSHOT, {
      values: { ...quietValues, vibrationMmS: null, cycleTimeMs: 1190 }, cleared: ['vibrationMmS'], plcState: 'UNKNOWN', live: true, lastSampleAt: now
    })
    expect(merged).toMatchObject({ vibrationMmS: null, cycleTimeMs: 1190, powerKw: SNAPSHOT.powerKw, state: 'UNKNOWN' })
    // A quiet stream does not decide anything over the polled snapshot.
    expect(mergeStreamTelemetry(SNAPSHOT, { values: quietValues, cleared: ['vibrationMmS'], plcState: 'UNKNOWN', live: false, lastSampleAt: now })).toEqual(SNAPSHOT)
  })

  it('end to end: the stream clears a value its PLC block stopped reporting, and the kiosk shows no data for it', () => {
    const stream = useTelemetryStream({ target: 'station-1' })
    const sample = (values: Record<string, number | null>): MaintenanceEvent => ({
      type: 'StationOscillationReceived', stationName: 'station-1', timestamp: '',
      summary: { stationId: 'station-1', vibrationMmS: null, spindleRpm: null, cycleTimeMs: null, powerKw: null, temperatureC: null, frequencyHz: null, operationalStatus: null, ...values }
    })
    const shown = () => mergeStreamTelemetry(SNAPSHOT, {
      values: stream.latestValues.value, plcState: stream.latestPlcState.value, live: stream.signalState.value === 'live',
      lastSampleAt: stream.lastHeartbeat.value?.toISOString() ?? null, cleared: stream.clearedMetrics.value
    })
    stream.handleEvent(sample({ vibrationMmS: 0.9, powerKw: 3.4 }))
    expect(shown()).toMatchObject({ vibrationMmS: 0.9, powerKw: 3.4 })
    stream.handleEvent(sample({ powerKw: 3.5 }))
    expect(shown()).toMatchObject({ vibrationMmS: null, powerKw: 3.5 })
    stream.handleEvent({ type: 'StationTelemetryReceived', stationName: 'station-1', timestamp: '', summary: { stationId: 'station-1', operationalStatus: null } })
    expect(shown().state).toBe('UNKNOWN')
  })

  it('without a snapshot (sessions) shows the stream, and its last values as STALE once it goes quiet', () => {
    expect(mergeStreamTelemetry(null, null)).toEqual(emptyTerminalTelemetry())
    const live = mergeStreamTelemetry(null, { values: { ...quietValues, vibrationMmS: 1.1 }, plcState: 'RUNNING', live: true, lastSampleAt: now })
    expect(live).toMatchObject({ state: 'RUNNING', vibrationMmS: 1.1, cycleTimeMs: null, lastDataAt: now })
    const quiet = mergeStreamTelemetry(null, { values: { ...quietValues, vibrationMmS: 1.1 }, plcState: 'RUNNING', live: false, lastSampleAt: '2026-11-17T07:00:00Z' })
    expect(quiet).toMatchObject({ state: 'STALE', vibrationMmS: 1.1, lastDataAt: '2026-11-17T07:00:00Z' })
    expect(terminalTelemetryFreshness(quiet).stale).toBe(true)
  })
})
