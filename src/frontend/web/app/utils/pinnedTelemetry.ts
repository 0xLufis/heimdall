/**
 * Pinned station measurements on the overview (pinned on the telemetry page, Live tab; kept per browser by
 * `useTelemetryMetrics`). The overview shows each pin's current value from the station's telemetry: the last live
 * sample (`StationOscillationReceived`) when one arrived, else the backend's snapshot (`/api/v1/analytics/station-kpis`).
 * A value the station does not report is null ("No data"), never 0 and never the value it had when it was pinned.
 */
import type { StationOscillationData, StationTelemetryKpi } from '~/composables/useStationTelemetry'
import type { MessageKey } from '~/locales'

export interface PinnableMetric {
  /** English name, stored with a pin (`metricName`) so a pin stays readable without the catalogue. */
  label: string
  /** The translated name shown on the telemetry page and the overview. */
  labelKey: MessageKey
  unit: string
  digits: number
  /** The field in the station snapshot and the live sample. */
  quantity: 'cycleTimeMs' | 'vibrationMmS' | 'temperatureC' | 'spindleRpm' | 'powerKw' | 'frequencyHz'
}

/** The live metrics of the telemetry page that can be pinned, by stream key. */
export const PINNABLE_METRICS: Record<string, PinnableMetric> = {
  cycleTimeMs: { labelKey: 'telemetry.metric.cycleTimeMs', label: 'Cycle Time', unit: 'ms', digits: 0, quantity: 'cycleTimeMs' },
  vibrationMmS: { labelKey: 'telemetry.metric.vibrationMmS', label: 'Vibration RMS', unit: 'mm/s', digits: 2, quantity: 'vibrationMmS' },
  spindleTempC: { labelKey: 'telemetry.metric.spindleTempC', label: 'Temperature', unit: '°C', digits: 1, quantity: 'temperatureC' },
  spindleRpm: { labelKey: 'telemetry.metric.spindleRpm', label: 'Spindle Speed', unit: 'RPM', digits: 0, quantity: 'spindleRpm' },
  powerKw: { labelKey: 'telemetry.metric.powerKw', label: 'Active Power', unit: 'kW', digits: 2, quantity: 'powerKw' },
  frequencyHz: { labelKey: 'telemetry.metric.frequencyHz', label: 'Line Frequency', unit: 'Hz', digits: 2, quantity: 'frequencyHz' }
}

export interface PinnedReading {
  value: number | null
  /** Epoch ms of the sample or snapshot the value comes from; null when unknown. */
  at: number | null
  source: 'live' | 'snapshot' | 'none'
}

const finite = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null)

/** The current value of a pinned metric from what the station reported; `none` for an unknown metric or station. */
export function pinnedReading(metricKey: string, kpi: StationTelemetryKpi | null, live: StationOscillationData | null): PinnedReading {
  const metric = PINNABLE_METRICS[metricKey]
  if (!metric) return { value: null, at: null, source: 'none' }
  const snapshotAt = kpi?.lastTelemetryAt ? Date.parse(kpi.lastTelemetryAt) : NaN
  // A live sample newer than the snapshot wins, also when it says "no value" (null clears).
  if (live && (!Number.isFinite(snapshotAt) || live.timestamp >= snapshotAt)) {
    return { value: finite(live[metric.quantity]), at: live.timestamp, source: 'live' }
  }
  if (kpi) return { value: finite(kpi[metric.quantity]), at: Number.isFinite(snapshotAt) ? snapshotAt : null, source: 'snapshot' }
  return { value: null, at: null, source: 'none' }
}

export function formatPinnedValue(metricKey: string, value: number | null): string {
  if (value === null) return 'No data'
  const digits = PINNABLE_METRICS[metricKey]?.digits ?? 1
  return value.toFixed(digits)
}
