/**
 * Time zones in the UI: the IANA list the browser knows, each with its current offset, for the
 * organisation time-zone picker and for labels that say which zone a day bucket or a schedule uses.
 * The day-bucket arithmetic itself is in `shared/timeZones.ts` (BFF and UI).
 */
import type { SearchableSelectOption } from '~/lib/choice'
import { DEFAULT_TIME_ZONE } from '../../shared/timeZones'

export { DEFAULT_TIME_ZONE }

/** Zones offered when `Intl.supportedValuesOf` is missing (older browsers, test runtimes). */
const FALLBACK_ZONES = ['Europe/Berlin', 'Europe/Budapest', 'Europe/London', 'America/New_York', 'America/Chicago', 'America/Los_Angeles', 'Asia/Shanghai', 'Asia/Tokyo']

/** Every IANA zone the runtime knows, `UTC` first; `current` is kept even when the runtime does not list it. */
export function ianaTimeZones(current?: string | null): string[] {
  let zones: string[] = []
  try {
    zones = (Intl as unknown as { supportedValuesOf?: (key: string) => string[] }).supportedValuesOf?.('timeZone') ?? []
  } catch {
    zones = []
  }
  if (!zones.length) zones = FALLBACK_ZONES
  const list = [DEFAULT_TIME_ZONE, ...zones.filter(z => z !== DEFAULT_TIME_ZONE)]
  if (current && !list.includes(current)) list.unshift(current)
  return list
}

/** The zone's offset from UTC at the instant, in minutes (east positive); null for an unknown zone. */
export function utcOffsetMinutes(timeZone: string, at: number | Date = Date.now()): number | null {
  try {
    const parts = new Intl.DateTimeFormat('en-US', {
      timeZone, hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit'
    }).formatToParts(new Date(at))
    const n = (type: string) => Number(parts.find(p => p.type === type)?.value)
    const asUtc = Date.UTC(n('year'), n('month') - 1, n('day'), n('hour'), n('minute'), n('second'))
    const instant = Math.floor(new Date(at).getTime() / 1000) * 1000
    return Math.round((asUtc - instant) / 60000)
  } catch {
    return null
  }
}

/** `UTC+01:00`, `UTC-05:30`, `UTC±00:00`. */
export function formatUtcOffset(minutes: number | null | undefined): string {
  if (minutes === null || minutes === undefined || !Number.isFinite(minutes)) return ''
  if (minutes === 0) return 'UTC±00:00'
  const abs = Math.abs(minutes)
  return `UTC${minutes > 0 ? '+' : '-'}${String(Math.floor(abs / 60)).padStart(2, '0')}:${String(abs % 60).padStart(2, '0')}`
}

/** `Europe/Berlin (UTC+01:00)`; plain `UTC` for UTC; the bare id for a zone the runtime does not know. */
export function timeZoneLabel(timeZone: string | null | undefined, at: number | Date = Date.now()): string {
  const zone = timeZone || DEFAULT_TIME_ZONE
  if (zone === DEFAULT_TIME_ZONE) return DEFAULT_TIME_ZONE
  const offset = formatUtcOffset(utcOffsetMinutes(zone, at))
  return offset ? `${zone.replace(/_/g, ' ')} (${offset})` : zone
}

/**
 * Options for the searchable combobox: the zone id (underscores as spaces) with its current offset
 * as the second line. The offset text is searched too, so "+05:30" finds Asia/Kolkata.
 */
export function timeZoneSelectOptions(current?: string | null, at: number | Date = Date.now()): SearchableSelectOption<string>[] {
  return ianaTimeZones(current).map(zone => ({
    id: zone,
    label: zone.replace(/_/g, ' '),
    sublabel: formatUtcOffset(utcOffsetMinutes(zone, at)) || undefined
  }))
}
