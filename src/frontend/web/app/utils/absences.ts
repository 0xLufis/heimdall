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

/**
 * The `endDate` to send for an absence whose last day is the calendar date `day` (`yyyy-MM-dd`): the end of that
 * day in the viewer's zone, with its offset, so the person counts as absent through that whole day (the backend
 * compares instants) and the date shown back (`formatCalendarDate`, the value's own date part) is still `day`.
 * Null for anything that is not a calendar date.
 */
export function absenceEndOfDay(day: string, zoneOffsetMinutes?: number): string | null {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec((day || '').trim())
  if (!m) return null
  const [, y, mo, d] = m
  const offset = zoneOffsetMinutes ?? -new Date(Number(y), Number(mo) - 1, Number(d), 23, 59, 59).getTimezoneOffset()
  const sign = offset < 0 ? '-' : '+'
  const abs = Math.abs(offset)
  const hh = String(Math.floor(abs / 60)).padStart(2, '0')
  const mm = String(abs % 60).padStart(2, '0')
  return `${y}-${mo}-${d}T23:59:59${sign}${hh}:${mm}`
}

/** The calendar date part (`yyyy-MM-dd`) of a stored start or end date (the date picker, day comparisons); '' when there is none. */
export function calendarDayOf(endDate: string | null | undefined): string {
  const m = /^(\d{4}-\d{2}-\d{2})/.exec((endDate || '').trim())
  return m ? m[1]! : ''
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
