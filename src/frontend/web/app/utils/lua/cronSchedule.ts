/**
 * Cron helpers for the Lua schedule editor: presets (every N minutes, hourly, daily at, weekly on, monthly) that
 * build 5-field expressions, the reverse (an existing expression back to its preset), a human-readable description
 * and a quick local syntax check. The backend (Cronos) stays authoritative: it validates on save and computes the
 * next runs (`POST /api/v1/lua/schedules/preview`).
 */

export type CronPresetKind = 'minutes' | 'hourly' | 'daily' | 'weekly' | 'monthly' | 'custom'

export interface CronPreset {
  kind: CronPresetKind
  /** minutes: every N minutes (1-59). */
  everyMinutes: number
  /** hourly: minute past the hour; daily/weekly/monthly: time of day. */
  minute: number
  hour: number
  /** weekly: days of week, 0 = Sunday. */
  weekdays: number[]
  /** monthly: day of month (1-31). */
  dayOfMonth: number
  /** custom: the raw expression. */
  expression: string
}

export const DEFAULT_PRESET: CronPreset = {
  kind: 'hourly',
  everyMinutes: 5,
  minute: 0,
  hour: 6,
  weekdays: [1],
  dayOfMonth: 1,
  expression: '0 * * * *'
}

export const WEEKDAY_NAMES = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday']
const MONTH_NAMES = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December']
const MONTH_ALIASES = ['JAN', 'FEB', 'MAR', 'APR', 'MAY', 'JUN', 'JUL', 'AUG', 'SEP', 'OCT', 'NOV', 'DEC']
const DAY_ALIASES = ['SUN', 'MON', 'TUE', 'WED', 'THU', 'FRI', 'SAT']

const MACROS: Record<string, string> = {
  '@yearly': '0 0 1 1 *',
  '@annually': '0 0 1 1 *',
  '@monthly': '0 0 1 * *',
  '@weekly': '0 0 * * 0',
  '@daily': '0 0 * * *',
  '@midnight': '0 0 * * *',
  '@hourly': '0 * * * *',
  '@every_minute': '* * * * *'
}

const clampInt = (value: number, min: number, max: number) =>
  Math.min(max, Math.max(min, Math.round(Number.isFinite(value) ? value : min)))

/** The 5-field expression of a preset. */
export function buildCron(preset: CronPreset): string {
  const minute = clampInt(preset.minute, 0, 59)
  const hour = clampInt(preset.hour, 0, 23)
  switch (preset.kind) {
    case 'minutes': {
      const n = clampInt(preset.everyMinutes, 1, 59)
      return n === 1 ? '* * * * *' : `*/${n} * * * *`
    }
    case 'hourly':
      return `${minute} * * * *`
    case 'daily':
      return `${minute} ${hour} * * *`
    case 'weekly': {
      const days = [...new Set(preset.weekdays.map(d => clampInt(d, 0, 6)))].sort((a, b) => a - b)
      return `${minute} ${hour} * * ${days.length ? days.join(',') : '*'}`
    }
    case 'monthly':
      return `${minute} ${hour} ${clampInt(preset.dayOfMonth, 1, 31)} * *`
    default:
      return preset.expression.trim()
  }
}

const isNum = (s: string) => /^\d+$/.test(s)

/** The preset an expression was built from (custom when it is not one of the presets). */
export function presetFromCron(expression: string | null | undefined): CronPreset {
  const raw = (expression ?? '').trim()
  const base: CronPreset = { ...DEFAULT_PRESET, weekdays: [...DEFAULT_PRESET.weekdays], kind: 'custom', expression: raw }
  const fields = (MACROS[raw.toLowerCase()] ?? raw).split(/\s+/)
  if (fields.length !== 5) return base
  const [m, h, dom, mon, dow] = fields as [string, string, string, string, string]
  if (mon !== '*') return base
  if (h === '*' && dom === '*' && dow === '*') {
    if (m === '*') return { ...base, kind: 'minutes', everyMinutes: 1 }
    const step = /^\*\/(\d+)$/.exec(m)
    if (step) return { ...base, kind: 'minutes', everyMinutes: Number(step[1]) }
    if (isNum(m)) return { ...base, kind: 'hourly', minute: Number(m) }
    return base
  }
  if (!isNum(m) || !isNum(h)) return base
  const timed = { ...base, minute: Number(m), hour: Number(h) }
  if (dom === '*' && dow === '*') return { ...timed, kind: 'daily' }
  if (dom === '*' && /^\d(,\d)*$/.test(dow)) return { ...timed, kind: 'weekly', weekdays: dow.split(',').map(Number).map(d => (d === 7 ? 0 : d)) }
  if (isNum(dom) && dow === '*') return { ...timed, kind: 'monthly', dayOfMonth: Number(dom) }
  return base
}

const FIELD_RANGES: Array<{ name: string; min: number; max: number; aliases?: string[] }> = [
  { name: 'minute', min: 0, max: 59 },
  { name: 'hour', min: 0, max: 23 },
  { name: 'day of month', min: 1, max: 31 },
  { name: 'month', min: 1, max: 12, aliases: MONTH_ALIASES },
  { name: 'day of week', min: 0, max: 7, aliases: DAY_ALIASES }
]

function fieldValue(token: string, range: (typeof FIELD_RANGES)[number]): number | null {
  if (isNum(token)) return Number(token)
  const alias = range.aliases?.indexOf(token.toUpperCase()) ?? -1
  if (alias < 0) return null
  return range.name === 'month' ? alias + 1 : alias
}

/** A quick local check of a 5-field expression: null when it looks valid, otherwise the reason. */
export function cronError(expression: string | null | undefined): string | null {
  const raw = (expression ?? '').trim()
  if (!raw) return 'A cron expression is required.'
  if (raw.startsWith('@')) return MACROS[raw.toLowerCase()] ? null : `Unknown macro ${raw}.`
  const fields = raw.split(/\s+/)
  if (fields.length !== 5) return `A cron expression has 5 fields (minute hour day-of-month month day-of-week); this one has ${fields.length}.`
  for (let i = 0; i < 5; i++) {
    const range = FIELD_RANGES[i]!
    for (const part of fields[i]!.split(',')) {
      const [body, step, ...rest] = part.split('/')
      if (rest.length || body === undefined || body === '') return `Invalid ${range.name} field '${fields[i]}'.`
      if (step !== undefined && (!isNum(step) || Number(step) === 0)) return `Invalid step in the ${range.name} field.`
      if (body === '*' || body === '?') continue
      const bounds = body.split('-')
      if (bounds.length > 2) return `Invalid ${range.name} field '${fields[i]}'.`
      for (const bound of bounds) {
        const value = fieldValue(bound, range)
        if (value === null) return `Invalid ${range.name} value '${bound}'.`
        if (value < range.min || value > range.max) return `The ${range.name} must be between ${range.min} and ${range.max}.`
      }
    }
  }
  return null
}

const pad = (n: number) => String(n).padStart(2, '0')

function listOf(items: string[]): string {
  if (items.length <= 1) return items.join('')
  return `${items.slice(0, -1).join(', ')} and ${items[items.length - 1]}`
}

/** Expands a numeric field (numbers, ranges, lists; no steps) into its values, or null. */
function expand(field: string, range: (typeof FIELD_RANGES)[number]): number[] | null {
  const values: number[] = []
  for (const part of field.split(',')) {
    if (part.includes('/')) return null
    const bounds = part.split('-').map(b => fieldValue(b, range))
    if (bounds.some(b => b === null)) return null
    const [from, to = from] = bounds as number[]
    if (from! > to!) return null
    for (let v = from!; v <= to!; v++) values.push(v)
  }
  return values
}

function describeDays(dom: string, mon: string, dow: string): string {
  const parts: string[] = []
  if (dow !== '*' && dow !== '?') {
    const days = expand(dow, FIELD_RANGES[4]!)?.map(d => (d === 7 ? 0 : d))
    const unique = days ? [...new Set(days)].sort((a, b) => a - b) : null
    if (unique && unique.join(',') === '1,2,3,4,5') parts.push('on weekdays')
    else if (unique && unique.join(',') === '0,6') parts.push('on weekends')
    else if (unique) parts.push(`on ${listOf(unique.map(d => WEEKDAY_NAMES[d]!))}`)
    else parts.push(`on days of week ${dow}`)
  }
  if (dom !== '*' && dom !== '?') {
    const days = expand(dom, FIELD_RANGES[2]!)
    const text = days ? `on day ${listOf(days.map(String))} of the month` : `on days of month ${dom}`
    // Cron runs when either day field matches.
    parts.push(parts.length ? `or ${text}` : text)
  }
  if (mon !== '*') {
    const months = expand(mon, FIELD_RANGES[3]!)
    parts.push(months ? `in ${listOf(months.map(m => MONTH_NAMES[m - 1]!))}` : `in months ${mon}`)
  }
  return parts.join(' ')
}

/** A human-readable description of a cron expression ("Every 5 minutes", "At 06:30 on weekdays"); null when invalid. */
export function describeCron(expression: string | null | undefined): string | null {
  if (cronError(expression)) return null
  const raw = (expression ?? '').trim()
  const fields = (MACROS[raw.toLowerCase()] ?? raw).split(/\s+/)
  const [m, h, dom, mon, dow] = fields as [string, string, string, string, string]
  const days = describeDays(dom, mon, dow)
  const everyDay = !days
  const withDays = (time: string) => (days ? `${time} ${days}` : time)

  const minuteStep = /^\*\/(\d+)$/.exec(m)
  const hourStep = /^\*\/(\d+)$/.exec(h)
  if (h === '*') {
    if (m === '*') return withDays('Every minute')
    if (minuteStep) return withDays(Number(minuteStep[1]) === 1 ? 'Every minute' : `Every ${minuteStep[1]} minutes`)
    if (isNum(m)) return withDays(Number(m) === 0 ? 'Every hour, on the hour' : `Every hour at ${pad(Number(m))} minutes past`)
  }
  if (isNum(m) && hourStep) {
    return withDays(`Every ${hourStep[1]} hours at ${pad(Number(m))} minutes past`)
  }
  const hours = expand(h, FIELD_RANGES[1]!)
  if (isNum(m) && hours) {
    const times = hours.map(hour => `${pad(hour)}:${pad(Number(m))}`)
    const time = times.length > 4 ? `At ${pad(Number(m))} minutes past hours ${h}` : `At ${listOf(times)}`
    return everyDay ? `${time} every day` : `${time} ${days}`
  }
  return withDays(`At minute ${m}, hour ${h}`)
}

/** "Every 15 minutes", "Every 2 hours", "Every 90 seconds". */
export function describeInterval(seconds: number | null | undefined): string | null {
  if (!seconds || seconds <= 0) return null
  const units: Array<[number, string]> = [[86400, 'day'], [3600, 'hour'], [60, 'minute'], [1, 'second']]
  for (const [size, name] of units) {
    if (seconds % size === 0) {
      const n = seconds / size
      return n === 1 ? `Every ${name}` : `Every ${n} ${name}s`
    }
  }
  return `Every ${seconds} seconds`
}

/** IANA zones the browser knows (Intl), with UTC first; a short list when Intl cannot enumerate them. */
export function timeZoneOptions(current?: string | null): string[] {
  let zones: string[] = []
  try {
    const intl = Intl as unknown as { supportedValuesOf?: (key: string) => string[] }
    zones = intl.supportedValuesOf?.('timeZone') ?? []
  } catch {
    zones = []
  }
  if (!zones.length) {
    zones = ['Europe/Berlin', 'Europe/Budapest', 'Europe/London', 'America/New_York', 'America/Chicago', 'America/Los_Angeles', 'Asia/Shanghai', 'Asia/Tokyo']
  }
  const list = ['UTC', ...zones.filter(z => z !== 'UTC')]
  if (current && !list.includes(current)) list.unshift(current)
  return list
}

/** The viewer's own zone (for "use my time zone"). */
export function browserTimeZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
  } catch {
    return 'UTC'
  }
}

/** A run instant shown in the schedule's zone, e.g. "Mon 16 Nov 2026, 09:00 (America/New_York)". */
export function formatInZone(iso: string, timeZone: string): string {
  try {
    return new Intl.DateTimeFormat('en-GB', {
      weekday: 'short', day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false, timeZone
    }).format(new Date(iso))
  } catch {
    return new Date(iso).toISOString()
  }
}
