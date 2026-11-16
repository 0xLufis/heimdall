/**
 * Organisation time zones (backend `organization_settings.time_zone`): IANA ids, `UTC` by default.
 * Pure helpers shared by the BFF (day buckets of the dashboard ticket trend) and the UI.
 */

/** The zone of an organisation that has not chosen one. */
export const DEFAULT_TIME_ZONE = 'UTC'

const formatters = new Map<string, Intl.DateTimeFormat>()

function dayFormatter(timeZone: string): Intl.DateTimeFormat {
  let formatter = formatters.get(timeZone)
  if (!formatter) {
    // en-CA formats a date as YYYY-MM-DD.
    formatter = new Intl.DateTimeFormat('en-CA', { timeZone, year: 'numeric', month: '2-digit', day: '2-digit' })
    formatters.set(timeZone, formatter)
  }
  return formatter
}

/** The IANA id as the runtime spells it, or null for an unknown zone. `UTC` in any case is `UTC`. */
export function normalizeTimeZone(value: unknown): string | null {
  if (typeof value !== 'string') return null
  const id = value.trim()
  if (!id || id.length > 64) return null
  if (id.toUpperCase() === 'UTC') return DEFAULT_TIME_ZONE
  // Offsets ("+02:00") are accepted by newer runtimes but are not IANA names and have no daylight saving.
  if (!/^[A-Za-z][A-Za-z0-9_+-]*(\/[A-Za-z0-9_+-]+)+$/.test(id)) return null
  try {
    return new Intl.DateTimeFormat('en-US', { timeZone: id }).resolvedOptions().timeZone
  } catch {
    return null
  }
}

/** The calendar day (`YYYY-MM-DD`) the instant falls on in the zone. */
export function dayKeyIn(ms: number, timeZone: string = DEFAULT_TIME_ZONE): string {
  return dayFormatter(timeZone).format(new Date(ms))
}

/**
 * The `days` calendar days of the zone ending with the day of `now`, oldest first. Calendar
 * arithmetic, not multiples of 24 hours: a day is 23 or 25 hours long across a daylight-saving change.
 */
export function lastDayKeys(now: number, days: number, timeZone: string = DEFAULT_TIME_ZONE): string[] {
  const [year, month, day] = dayKeyIn(now, timeZone).split('-').map(Number) as [number, number, number]
  return Array.from({ length: days }, (_, i) =>
    new Date(Date.UTC(year, month - 1, day - (days - 1 - i))).toISOString().slice(0, 10))
}
