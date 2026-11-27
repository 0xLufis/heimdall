/**
 * Display helpers for a ticket's change history (`changeHistory`, written by the BFF and by the backend's
 * `TicketAuditTrail`). Most entries name a ticket property (`status`, `priority`, ...); the backend also writes
 * entries for task links (`TicketTaskLinkService`): `linkedTask` (old value: the unlinked task key, new value: the
 * linked one) and `linkedTaskBlocksClosure` (`blocking` / `not blocking`), and `escalationAcknowledged` (new value
 * `L<level>`; its note says it all: "Escalation L2 acknowledged", or "...: work picked up"), and the closing note's
 * amendments (`closingNoteIssue`, `closingNoteImmediateAction`, `closingNoteRootCause`, `closingNoteLongTermAction`,
 * `closingNoteFreeText`; `closingNote` when a new resolution replaced an earlier note).
 */

import { ticketStatus } from './stationStatus'
import { currentAppLocale, enumText, hasMessage, translate, type MessageKey } from '~/composables/useAppI18n'
import { escalationActorLabel } from './escalationMatrix'

/** A message in the current language. */
const tr = (key: MessageKey, params?: Record<string, string | number>) => translate(currentAppLocale(), key, params)

/** The note the backend writes on every status change (`PATCH /status`); it says nothing the title does not. */
const GENERIC_STATUS_NOTE = 'Status changed'

const FIELD_LABELS: Record<string, string> = {
  assignedTo: 'assignee',
  closingNote: 'closing note',
  closingNoteIssue: 'closing note: issue',
  closingNoteImmediateAction: 'closing note: immediate action',
  closingNoteRootCause: 'closing note: root cause',
  closingNoteLongTermAction: 'closing note: long-term action',
  closingNoteFreeText: 'closing note: technician\'s note',
  linkedTask: 'linked task',
  linkedTaskBlocksClosure: 'linked task blocks closure'
}

/** Fields whose history note is the whole event (its title); their values are not repeated. */
const NOTE_IS_TITLE_FIELDS = new Set(['escalationAcknowledged'])

/** The label of a history entry's field in the current language (the field name itself when it has no label). */
export function historyFieldLabel(field: string | null | undefined): string {
  if (!field) return tr('tickets.history.change')
  const key = `tickets.history.field.${field}`
  return hasMessage(key) ? translate(currentAppLocale(), key) : FIELD_LABELS[field] ?? field
}

/** Values the backend writes as fixed words (`linkedTaskBlocksClosure`: "blocking" / "not blocking"), by their text. */
const VALUE_KEYS: Record<string, MessageKey> = {
  'blocking': 'tickets.history.value.blocking',
  'not blocking': 'tickets.history.value.notBlocking'
}

/**
 * A history value as text; a missing value (a task linked or unlinked, a field set for the first time) is "none", a
 * boolean and the backend's fixed value words are translated, anything else (names, keys, numbers) stays as stored.
 */
export function historyValueText(value: unknown): string {
  if (value === null || value === undefined || value === '') return tr('tickets.history.none')
  if (typeof value === 'boolean') return tr(value ? 'common.words.yes' : 'common.words.no')
  const text = typeof value === 'string' ? value : String(value)
  return VALUE_KEYS[text] ? tr(VALUE_KEYS[text]) : text
}

/**
 * History notes the backend writes as fixed English sentences (`MaintenanceTicketRepository`,
 * `TicketClosingNoteRules`), by field and text: they are codes in all but name, so the timeline shows them in the
 * current language. A note with run-time parts (a task key, a reason, a person) has no code and stays as stored.
 */
const NOTE_KEYS: Record<string, MessageKey> = {
  'status|Resolved with closing note': 'tickets.history.note.resolvedWithClosingNote',
  'closingNote|Closing note replaced by a new resolution': 'tickets.history.note.closingNoteReplaced',
  'assignedTo|Unassigned': 'tickets.history.note.unassigned',
  'assignedTo|Handed over': 'tickets.history.note.handedOver',
  'lineStopDurationMinutes|Line-stop duration corrected': 'tickets.history.note.lineStopCorrected'
}

/** A change history note in the current language where the backend wrote a fixed sentence, else as stored. */
export function historyNoteText(field: string | null | undefined, note: string | null | undefined): string | null {
  if (!note) return note ?? null
  const key = NOTE_KEYS[`${field ?? ''}|${note}`] ?? (note === 'Closing note amended' && field?.startsWith('closingNote') ? 'tickets.history.note.closingNoteAmended' : undefined)
  return key ? tr(key) : note
}

/**
 * The title of an escalation acknowledgement (`escalationAcknowledged`, value `L2`): the backend's note
 * ("Escalation L2 acknowledged: work picked up") in the current language, from the level and whether work was
 * picked up; a note of another shape stays as stored.
 */
function acknowledgementTitle(level: unknown, note: string): string {
  const m = /^Escalation (L\d+) acknowledged(: work picked up)?$/.exec(note)
  if (!m) return note
  return tr(m[2] ? 'tickets.history.note.acknowledgedPickedUp' : 'tickets.history.note.acknowledged', { level: typeof level === 'string' && level ? level : m[1]! })
}

/** One entry of the ticket page's activity timeline: a note, or an event the ticket's own data records. */
export type TicketTimelineEntry<C extends TimelineComment = TimelineComment> =
  | { kind: 'comment'; at: string; id: string; comment: C }
  | { kind: 'event'; at: string; id: string; title: string; by: string | null; detail: string | null }

export interface TimelineComment { id: string; createdAt: string }

export interface TimelineTicket<C extends TimelineComment = TimelineComment> {
  createdAt: string
  reportedByUserName?: string | null
  startedAt?: string | null
  resolvedAt?: string | null
  status?: string | null
  escalatedAt?: string | null
  escalatedBy?: string | null
  escalationReason?: string | null
  escalationClosedAt?: string | null
  escalationClosedBy?: string | null
  pendingReason?: string | null
  pendingDetails?: string | null
  comments?: C[] | null
  changeHistory?: Array<{ id?: string; timestamp?: string; changedBy?: string; field?: string; oldValue?: unknown; newValue?: unknown; note?: string }> | null
}

/**
 * The ticket's notes and the events its own data records, oldest first: reported (`createdAt`), work started
 * (`startedAt`), last resolved or closed (`resolvedAt`), the current escalation and its end, and every change
 * history entry. The backend records every status change (`PATCH /status`, the closing endpoints, auto-close) with
 * the caller and the time, so Start, Pending, Resolve, Close and Reopen each appear with their author; statuses are
 * shown by their labels (`ticketStatus`). Nothing is inferred: a change the backend did not record does not appear.
 */
export function ticketTimeline<C extends TimelineComment>(ticket: TimelineTicket<C>): Array<TicketTimelineEntry<C>> {
  const entries: Array<TicketTimelineEntry<C>> = []
  const event = (id: string, at: string | null | undefined, title: string, by?: string | null, detail?: string | null) => {
    if (at && Number.isFinite(Date.parse(at))) entries.push({ kind: 'event', id, at, title, by: by ? escalationActorLabel(by) : null, detail: detail || null })
  }
  event('created', ticket.createdAt, tr('tickets.history.reported'), ticket.reportedByUserName)
  event('started', ticket.startedAt, tr('tickets.history.workStarted'))
  event('resolved', ticket.resolvedAt, tr(ticket.status === 'Closed' ? 'tickets.history.closed' : ticket.status === 'Resolved' ? 'tickets.history.resolved' : 'tickets.history.lastResolvedOrClosed'))
  event('escalated', ticket.escalatedAt, tr('tickets.history.escalated'), ticket.escalatedBy, ticket.escalationReason)
  event('deescalated', ticket.escalationClosedAt, tr('tickets.history.escalationEnded'), ticket.escalationClosedBy)
  // The history records a status change without the pending reason; the ticket keeps the reason of its current
  // hold. It is shown on the change that started that hold (the last one into Pending), never on earlier ones.
  const history = ticket.changeHistory ?? []
  const currentHoldIndex = ticket.status === 'Pending'
    ? history.reduce((last, change, i) => (change.field === 'status' && change.newValue === 'Pending' ? i : last), -1)
    : -1
  const reason = ticket.pendingReason && ticket.pendingReason !== 'None' ? enumText('tickets.pendingReason', ticket.pendingReason) : ''
  const holdText = [reason, ticket.pendingDetails ?? ''].filter(Boolean).join(': ')
  for (const [i, change] of history.entries()) {
    const field = historyFieldLabel(change.field)
    const isStatus = change.field === 'status'
    const statusText = (value: unknown) => (value === null || value === undefined || value === '' ? tr('tickets.history.none') : ticketStatus(String(value)).label)
    const noteIsTitle = NOTE_IS_TITLE_FIELDS.has(change.field ?? '') && !!change.note
    const title = isStatus
      ? tr('tickets.history.statusChange', { from: statusText(change.oldValue), to: statusText(change.newValue) })
      : noteIsTitle
        ? (change.field === 'escalationAcknowledged' ? acknowledgementTitle(change.newValue, change.note!) : change.note!)
        : tr('tickets.history.fieldChange', { field, from: historyValueText(change.oldValue), to: historyValueText(change.newValue) })
    const note = (isStatus && change.note === GENERIC_STATUS_NOTE) || noteIsTitle ? null : historyNoteText(change.field, change.note)
    const detail = i === currentHoldIndex && holdText ? [note, holdText].filter(Boolean).join(' · ') : note
    event(`change-${change.id ?? i}`, change.timestamp, title, change.changedBy, detail)
  }
  for (const comment of ticket.comments ?? []) {
    if (comment.createdAt) entries.push({ kind: 'comment', id: `comment-${comment.id}`, at: comment.createdAt, comment })
  }
  return entries.sort((a, b) => Date.parse(a.at) - Date.parse(b.at))
}

interface MergeableTicket {
  changeHistory?: unknown[] | null
  comments?: unknown[] | null
  attachments?: unknown[] | null
}

/**
 * The ticket page's copy after a row of the shared ticket list changed. List rows (the BFF list, SignalR updates)
 * carry fewer fields than the ticket read: no change history, often no notes or attachments, no start time. The
 * row's defined fields win (status, assignee, priority: the live state), a field the row leaves out keeps the
 * page's value, and the history, notes and attachments are replaced only by a list that is at least as long, so a
 * reload of the list never empties the timeline.
 */
export function mergeListRowIntoTicket<T extends MergeableTicket>(ticket: T, row: Partial<T>): T {
  const merged: Record<string, unknown> = { ...(ticket as object) }
  for (const [key, value] of Object.entries(row)) {
    if (value === undefined) continue
    if (key === 'changeHistory' || key === 'comments' || key === 'attachments') {
      const current = (ticket as unknown as Record<string, unknown>)[key]
      if (Array.isArray(current) && (!Array.isArray(value) || value.length < current.length)) continue
    }
    merged[key] = value
  }
  return merged as T
}
