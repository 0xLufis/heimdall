/**
 * Technician absences (`GET /api/v1/Technician/absences`, `ShiftAbsence`) as the web app shows and writes them.
 * The backend counts an absence as current while `active && startDate <= now && endDate >= now` (the candidates'
 * `isOutOfOffice`, the escalation's backup routing); the attendance page and the ticket form's suggestion use the
 * same rule here, so an absence whose end has passed no longer reads "Absent".
 */

/** An absence as the backend answers it (the fields the web app reads). */
export interface AbsenceRow {
  id: string
  technicianId?: string | null
  technicianName?: string | null
  reason?: string | null
  startDate?: string | null
  endDate?: string | null
  backupTechnicianId?: string | null
  backupTechnicianName?: string | null
  active?: boolean | null
  markedBy?: string | null
  /** Owning organisation; null = global (platform-owned). */
  organizationId?: string | null
}

/** `current`: absent now; `upcoming`: starts later; `ended`: its end has passed; `inactive`: switched off. */
export type AbsenceState = 'current' | 'upcoming' | 'ended' | 'inactive'

const instant = (value: unknown): number | null => {
  if (typeof value !== 'string' || !value.trim()) return null
  const t = Date.parse(value)
  return Number.isFinite(t) ? t : null
}

/** Where an absence stands at `now` (the backend's rule). An absence without a readable end has ended. */
export function absenceState(a: Pick<AbsenceRow, 'active' | 'startDate' | 'endDate'>, now: number = Date.now()): AbsenceState {
  if (a.active === false) return 'inactive'
  const end = instant(a.endDate)
  if (end === null || end < now) return 'ended'
  const start = instant(a.startDate)
  if (start !== null && start > now) return 'upcoming'
  return 'current'
}

/** Whether `a` belongs to the person (by user id when both have one, else by name). */
export function absenceIsOf(a: Pick<AbsenceRow, 'technicianId' | 'technicianName'>, person: { id?: string | null, name?: string | null }): boolean {
  if (a.technicianId && person.id) return a.technicianId === person.id
  return !!a.technicianName && !!person.name && a.technicianName === person.name
}

/**
 * The person's absence that matters at `now`: the current one, else the next upcoming one, else the latest ended
 * one (still listed, so it can be removed). Null when the person has none.
 */
export function absenceOf<T extends AbsenceRow>(absences: readonly T[], person: { id?: string | null, name?: string | null }, now: number = Date.now()): T | null {
  const own = absences.filter(a => absenceIsOf(a, person))
  const by = (state: AbsenceState) => own.filter(a => absenceState(a, now) === state)
  const current = by('current')
  if (current.length) return current[0]!
  const upcoming = by('upcoming').sort((x, y) => (instant(x.startDate) ?? 0) - (instant(y.startDate) ?? 0))
  if (upcoming.length) return upcoming[0]!
  const past = own.filter(a => absenceState(a, now) !== 'current').sort((x, y) => (instant(y.endDate) ?? 0) - (instant(x.endDate) ?? 0))
  return past[0] ?? null
}

/** The offset (minutes east of UTC) of the viewer's zone at that local date and time. */
function localOffsetMinutes(y: number, mo: number, d: number, h: number, mi: number, sec: number): number {
  return -new Date(y, mo - 1, d, h, mi, sec).getTimezoneOffset()
}

/** The UTC instant (`…Z`) of the local wall-clock time `day` `h:mi:sec` in a zone `offset` minutes east of UTC. */
function utcInstant(day: string, h: number, mi: number, sec: number, zoneOffsetMinutes?: number): string | null {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec((day || '').trim())
  if (!m) return null
  const [y, mo, d] = [Number(m[1]), Number(m[2]), Number(m[3])]
  const offset = zoneOffsetMinutes ?? localOffsetMinutes(y, mo, d, h, mi, sec)
  return new Date(Date.UTC(y, mo - 1, d, h, mi, sec) - offset * 60_000).toISOString().replace('.000Z', 'Z')
}

/**
 * The `endDate` to send for an absence whose last day is the calendar date `day` (`yyyy-MM-dd`): the end of that
 * day in the viewer's zone, as a UTC instant, so the person counts as absent through that whole local day. UTC
 * because the backend stores `timestamp with time zone` and refuses any other offset (r10: an offset of +01:00
 * made every new absence fail with 500). Null for anything that is not a calendar date.
 */
export function absenceEndOfDay(day: string, zoneOffsetMinutes?: number): string | null {
  return utcInstant(day, 23, 59, 59, zoneOffsetMinutes)
}

/**
 * The calendar day (`yyyy-MM-dd`) of a stored start or end date in the viewer's zone (the date picker, the notes,
 * day comparisons); a bare date is taken as it is. '' when there is none.
 */
export function calendarDayOf(value: string | null | undefined, zoneOffsetMinutes?: number): string {
  const text = (value || '').trim()
  if (/^\d{4}-\d{2}-\d{2}$/.test(text)) return text
  const t = Date.parse(text)
  if (!Number.isFinite(t)) {
    const m = /^(\d{4}-\d{2}-\d{2})/.exec(text)
    return m ? m[1]! : ''
  }
  const local = zoneOffsetMinutes === undefined ? new Date(t) : new Date(t + zoneOffsetMinutes * 60_000)
  const [y, mo, d] = zoneOffsetMinutes === undefined
    ? [local.getFullYear(), local.getMonth() + 1, local.getDate()]
    : [local.getUTCFullYear(), local.getUTCMonth() + 1, local.getUTCDate()]
  return `${y}-${String(mo).padStart(2, '0')}-${String(d).padStart(2, '0')}`
}

/** Whether an active absence covers the calendar date `day` (`yyyy-MM-dd`): its start day through its last day. */
export function absenceCoversDay(a: Pick<AbsenceRow, 'active' | 'startDate' | 'endDate'>, day: string): boolean {
  if (a.active === false || !day) return false
  const last = calendarDayOf(a.endDate)
  if (!last || day > last) return false
  const first = calendarDayOf(a.startDate)
  return !first || day >= first
}

/** The body of `POST` / `PUT /api/v1/Technician/absences` (`ShiftAbsenceWriteDto`). */
export interface AbsenceWriteBody {
  technicianId: string
  technicianName?: string
  reason: string
  startDate?: string
  endDate: string
  backupTechnicianId?: string
  backupTechnicianName?: string
  active: boolean
}

/**
 * The `startDate` to send for an absence whose first day is the calendar date `day`: now when that day is today (the
 * person is absent from now on, not from a midnight that has passed), else the start of that day in the viewer's
 * zone; a UTC instant like {@link absenceEndOfDay}. Null for anything that is not a calendar date.
 */
export function absenceStartOfDay(day: string, now: Date = new Date(), zoneOffsetMinutes?: number): string | null {
  if (!/^\d{4}-\d{2}-\d{2}$/.test((day || '').trim())) return null
  if (day.trim() === calendarDayOf(now.toISOString(), zoneOffsetMinutes)) return now.toISOString()
  return utcInstant(day, 0, 0, 0, zoneOffsetMinutes)
}
