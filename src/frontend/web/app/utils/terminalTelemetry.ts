/**
 * The station telemetry a kiosk terminal shows (`telemetry` of GET /api/terminal/machine/:id): the
 * station's latest real snapshot as the backend's kiosk station view reports it
 * (`TerminalStationTelemetryDto` of `GET /api/v1/terminal/stations/{key}`). Used by the BFF
 * (server/utils/terminalBackend.ts, by relative import) and the kiosk page.
 *
 * Every measurement is null until the station's PLC reported it, and the whole object is null when
 * the backend has no snapshot (or predates the field). Nothing is filled in: a missing value is shown
 * as "No data", never as a plausible number.
 */
import { formatDateTime } from './dateFormat'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

/** Kiosk text in the app's language (`kiosk.telemetry` messages); the BFF, which imports this file too, gets English. */
const tr = (key: string, params?: Record<string, string | number>) => translate(currentAppLocale(), `kiosk.telemetry.${key}`, params)

export interface TerminalTelemetry {
  /**
   * The backend's freshness verdict: NO_DATA, OFFLINE, STALE, UNKNOWN, or the state the PLC reported
   * (RUNNING, IDLE, WARNING, FAULTED, MAINTENANCE). Null when not reported.
   */
  state: string | null
  /** When the station last reported (ISO 8601), null when unknown. */
  lastDataAt: string | null
  cycleTimeMs: number | null
  spindleRpm: number | null
  temperatureC: number | null
  vibrationMmS: number | null
  powerKw: number | null
  totalPartsProduced: number | null
  scrapParts: number | null
  oee: number | null
}

export const TERMINAL_TELEMETRY_METRICS = [
  'cycleTimeMs', 'spindleRpm', 'temperatureC', 'vibrationMmS', 'powerKw', 'totalPartsProduced', 'scrapParts', 'oee'
] as const

export type TerminalTelemetryMetric = typeof TERMINAL_TELEMETRY_METRICS[number]

/** Shown for a value the station has not reported (English; on screen {@link terminalNoDataText} in the app's language). */
export const TERMINAL_NO_DATA = 'No data'

/** "No data" in the app's language. */
export function terminalNoDataText(): string {
  return tr('noData')
}

const finiteOrNull = (value: unknown): number | null =>
  typeof value === 'number' && Number.isFinite(value) ? value : null

const textOrNull = (value: unknown): string | null =>
  typeof value === 'string' && value.trim() !== '' ? value.trim() : null

/** camelCase field, else its PascalCase spelling (some ASP.NET answers). */
function field(raw: Record<string, unknown>, name: string): unknown {
  return raw[name] ?? raw[name.charAt(0).toUpperCase() + name.slice(1)]
}

/**
 * The telemetry object as the backend (or the BFF) sent it, with every field that is missing, null or
 * not a finite number as null. Null when there is no object at all.
 */
export function parseTerminalTelemetry(raw: unknown): TerminalTelemetry | null {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null
  const r = raw as Record<string, unknown>
  const state = textOrNull(field(r, 'state'))
  const telemetry: TerminalTelemetry = {
    state: state ? state.toUpperCase() : null,
    lastDataAt: textOrNull(field(r, 'lastDataAt')),
    cycleTimeMs: null,
    spindleRpm: null,
    temperatureC: null,
    vibrationMmS: null,
    powerKw: null,
    totalPartsProduced: null,
    scrapParts: null,
    oee: null
  }
  for (const metric of TERMINAL_TELEMETRY_METRICS) telemetry[metric] = finiteOrNull(field(r, metric))
  return telemetry
}

/** No snapshot: every value unknown. */
export function emptyTerminalTelemetry(): TerminalTelemetry {
  return parseTerminalTelemetry({})!
}

/** A reading with `digits` decimals (integers without), or "No data". 0 is a reading and shows as 0. */
export function formatTelemetryValue(value: number | null | undefined, digits = 1): string {
  if (typeof value !== 'number' || !Number.isFinite(value)) return terminalNoDataText()
  return value.toLocaleString(currentAppLocale() === 'hu' ? 'hu-HU' : 'en-US', { maximumFractionDigits: digits, minimumFractionDigits: 0 })
}

export type TerminalStateTone = 'ok' | 'info' | 'warn' | 'bad' | 'neutral'

/** Label (in the app's language) and tone of the station state; "No data" when nothing was reported. */
export function terminalStateDisplay(state: string | null | undefined): { label: string; tone: TerminalStateTone } {
  const s = (state || '').trim().toUpperCase()
  switch (s) {
    case 'RUNNING': return { label: tr('state.RUNNING'), tone: 'ok' }
    case 'IDLE': return { label: tr('state.IDLE'), tone: 'info' }
    case 'WARNING': return { label: tr('state.WARNING'), tone: 'warn' }
    case 'MAINTENANCE': return { label: tr('state.MAINTENANCE'), tone: 'warn' }
    case 'FAULTED': return { label: tr('state.FAULTED'), tone: 'bad' }
    case '':
    case 'NO_DATA': return { label: terminalNoDataText(), tone: 'neutral' }
    case 'STALE':
    case 'OFFLINE':
    case 'UNKNOWN': return { label: tr(`state.${s}`), tone: 'neutral' }
    default: return { label: s, tone: 'neutral' }
  }
}

/** Text colour of a state tone on the kiosk's dark background. */
export function terminalStateClass(tone: TerminalStateTone): string {
  switch (tone) {
    case 'ok': return 'text-emerald-400'
    case 'info': return 'text-cyan-400'
    case 'warn': return 'text-amber-400'
    case 'bad': return 'text-red-400'
    default: return 'text-slate-400'
  }
}

/** Local date and time in the app's one format (`2026-11-17 08:05`); empty for a missing or invalid timestamp. */
function shortTime(iso: string | null | undefined): string {
  const text = formatDateTime(iso)
  return text === '—' ? '' : text
}

/**
 * How current the shown values are. STALE / OFFLINE: the values are the station's last ones, "Last
 * value at <time>". No snapshot or NO_DATA: "No data". Otherwise the time of the data, when known.
 */
export function terminalTelemetryFreshness(telemetry: TerminalTelemetry | null | undefined): { stale: boolean; text: string } {
  const state = telemetry?.state?.toUpperCase() ?? null
  if (state === 'STALE' || state === 'OFFLINE') {
    const at = shortTime(telemetry?.lastDataAt)
    return { stale: true, text: at ? tr('lastValueAt', { time: at }) : tr('lastValueUnknown') }
  }
  const at = shortTime(telemetry?.lastDataAt)
  if (at) return { stale: false, text: tr('dataAt', { time: at }) }
  return { stale: false, text: !state || state === 'NO_DATA' ? terminalNoDataText() : '' }
}

/**
 * What the live telemetry stream (`useTelemetryStream`, maintenance hub) has reported for the station.
 * `values` are null until reported; `plcState` is the stream's `latestPlcState`, `'OFFLINE'` until the
 * stream reported a state (its placeholder, as StationLivePanel reads it).
 */
export interface TerminalStreamReading {
  values: {
    cycleTimeMs?: number | null
    vibrationMmS?: number | null
    spindleTempC?: number | null
    spindleRpm?: number | null
    powerKw?: number | null
  } | null | undefined
  plcState: string | null | undefined
  /** A sample arrived recently (the stream's `signalState === 'live'`). */
  live: boolean
  /** Arrival of the stream's last sample (ISO 8601); null while it has reported nothing. */
  lastSampleAt: string | null
  /**
   * Values the stream reported and then cleared because their PLC block no longer reports them (the
   * stream's `clearedMetrics`, by its value names): no data now, whatever an older snapshot says.
   */
  cleared?: readonly string[] | null
}

const STREAM_FIELDS: Array<[TerminalTelemetryMetric, keyof NonNullable<TerminalStreamReading['values']>]> = [
  ['cycleTimeMs', 'cycleTimeMs'],
  ['vibrationMmS', 'vibrationMmS'],
  ['temperatureC', 'spindleTempC'],
  ['spindleRpm', 'spindleRpm'],
  ['powerKw', 'powerKw']
]

/**
 * The values the kiosk shows: the polled snapshot (workstation kiosks; null for sessions and dev kiosks,
 * which have no kiosk station view), with what the live stream reported on top while it is live. A
 * reported 0 is a value; a value the stream never reported (null) and the stream's `'OFFLINE'`
 * placeholder state change nothing. A value the live stream cleared (its PLC block stopped reporting it)
 * is no data, not the snapshot's older reading; a state it cleared arrives as `UNKNOWN`. Without a
 * snapshot the stream's last values stay on screen as STALE, with their arrival time, once the stream
 * has gone quiet.
 */
export function mergeStreamTelemetry(snapshot: TerminalTelemetry | null | undefined, stream: TerminalStreamReading | null | undefined): TerminalTelemetry {
  const merged: TerminalTelemetry = snapshot ? { ...snapshot } : emptyTerminalTelemetry()
  if (!stream?.lastSampleAt) return merged
  // A quiet stream does not cover the polled snapshot with older values.
  if (snapshot && !stream.live) return merged
  for (const [metric, source] of STREAM_FIELDS) {
    const value = stream.values?.[source]
    if (typeof value === 'number' && Number.isFinite(value)) merged[metric] = value
    else if (stream.cleared?.includes(source)) merged[metric] = null
  }
  const reported = typeof stream.plcState === 'string' ? stream.plcState.trim().toUpperCase() : ''
  if (reported && reported !== 'OFFLINE') merged.state = reported
  if (!merged.lastDataAt || Date.parse(stream.lastSampleAt) > Date.parse(merged.lastDataAt)) merged.lastDataAt = stream.lastSampleAt
  if (!snapshot && !stream.live) merged.state = 'STALE'
  return merged
}

/**
 * Text colour of a kiosk value tile: the metric's colour for a reading, neutral grey for "No data" (UI review r10:
 * an amber "No data" next to "LINK OK" read like a warning).
 */
export function terminalValueClass(value: number | null | undefined, readingClass: string): string {
  return value === null || value === undefined ? 'text-slate-500' : readingClass
}

/** Why every tile says "No data": no PLC value received from the station's controller yet; null when any is known. */
export function terminalNoDataReason(telemetry: TerminalTelemetry | null | undefined, controllerHostname: string | null): string | null {
  if (telemetry && TERMINAL_TELEMETRY_METRICS.some(m => telemetry[m] !== null && telemetry[m] !== undefined)) return null
  return controllerHostname ? tr('noValuesFrom', { host: controllerHostname }) : tr('noValues')
}
