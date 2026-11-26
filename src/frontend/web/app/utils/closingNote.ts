import type { ClosingNoteDraft, MaintenanceTicket, TicketClosingNote } from '~/types/maintenance'
import { pickField } from './backendTicketFields'

/**
 * The ticket's structured closing note (Issue, Immediate action, Root cause, Long-term action, plus the technician's
 * own free text) in the web app: reading it from the backend's flat `closingNote*` fields, the form's draft, the
 * client-side check that mirrors the server's (the server decides), and the request bodies of
 * `POST /api/v1/tickets/{id}/resolve` and `PATCH /api/v1/tickets/{id}/closing-note`.
 *
 * One type (`TicketClosingNote`) and one form (`components/tickets/ClosingNoteForm.vue`) serve every place that
 * writes a note, so a later "propose from free text" action (docs/architecture/SYSTEM_ARCHITECTURE.md 2.8.1) has a
 * single draft to fill.
 */

/** The server's limits (`TicketClosingNoteLimits`). */
export const CLOSING_NOTE_FIELD_MAX = 4000
export const CLOSING_NOTE_FREE_TEXT_MAX = 10000

/** The structured parts in display order, with their labels and whether resolving needs them. */
export const CLOSING_NOTE_PARTS = [
  { key: 'issue', label: 'Issue', required: true, hint: 'What was wrong' },
  { key: 'immediateAction', label: 'Immediate action', required: true, hint: 'What was done to restore operation' },
  { key: 'rootCause', label: 'Root cause', required: false, hint: 'Why it happened (can be added later)' },
  { key: 'longTermAction', label: 'Long-term action', required: false, hint: 'What prevents it from happening again (can be added later)' }
] as const satisfies ReadonlyArray<{ key: keyof ClosingNoteDraft, label: string, required: boolean, hint: string }>

const text = (value: unknown): string | null => (typeof value === 'string' && value.trim() ? value : null)

/** The closing note of a backend ticket (either casing), or null when it has none. */
export function ticketClosingNote(t: any): TicketClosingNote | null {
  const issue = text(pickField(t, 'closingNoteIssue', 'ClosingNoteIssue'))
  const immediateAction = text(pickField(t, 'closingNoteImmediateAction', 'ClosingNoteImmediateAction'))
  const rootCause = text(pickField(t, 'closingNoteRootCause', 'ClosingNoteRootCause'))
  const longTermAction = text(pickField(t, 'closingNoteLongTermAction', 'ClosingNoteLongTermAction'))
  const freeText = text(pickField(t, 'closingNoteFreeText', 'ClosingNoteFreeText'))
  const source = pickField(t, 'closingNoteSource', 'ClosingNoteSource')
  if (!source && !issue && !immediateAction && !rootCause && !longTermAction && !freeText) return null
  const reviewed = pickField(t, 'closingNoteReviewed', 'ClosingNoteReviewed')
  return {
    issue,
    immediateAction,
    rootCause,
    longTermAction,
    freeText,
    source: source === 'Converted' ? 'Converted' : 'Manual',
    converterId: text(pickField(t, 'closingNoteConverterId', 'ClosingNoteConverterId')),
    reviewed: typeof reviewed === 'boolean' ? reviewed : null,
    recordedBy: text(pickField(t, 'closingNoteRecordedBy', 'ClosingNoteRecordedBy')),
    recordedAt: text(pickField(t, 'closingNoteRecordedAt', 'ClosingNoteRecordedAt'))
  }
}

/** `{ closingNote }` for a mapped ticket: only when the payload carries note fields, so a row without them keeps the cached note. */
export function closingNoteField(t: any): Pick<MaintenanceTicket, 'closingNote'> | Record<string, never> {
  const keys = ['closingNoteSource', 'ClosingNoteSource', 'closingNoteIssue', 'ClosingNoteIssue', 'closingNoteFreeText', 'ClosingNoteFreeText']
  return keys.some(k => t && k in t) ? { closingNote: ticketClosingNote(t) } : {}
}

/** A note that holds free text only (a legacy resolution summary, a Lua or machine close): the four fields are still to be written. */
export function isFreeTextOnly(note: TicketClosingNote | null | undefined): boolean {
  return !!note && !note.issue && !note.immediateAction && !note.rootCause && !note.longTermAction && !!note.freeText
}

/** An empty draft for the resolve dialog. */
export function emptyClosingNoteDraft(): ClosingNoteDraft {
  return { issue: '', immediateAction: '', rootCause: '', longTermAction: '', freeText: '' }
}

/** The draft of an existing note (the edit form starts from it). */
export function closingNoteDraftOf(note: TicketClosingNote | null | undefined): ClosingNoteDraft {
  return {
    issue: note?.issue ?? '',
    immediateAction: note?.immediateAction ?? '',
    rootCause: note?.rootCause ?? '',
    longTermAction: note?.longTermAction ?? '',
    freeText: note?.freeText ?? ''
  }
}

/**
 * Why the draft cannot be saved, per part (empty when it can). Resolving needs Issue and Immediate action; an
 * amendment may not clear them once the note has them. Every part has the server's length limit.
 */
export function closingNoteProblems(draft: ClosingNoteDraft, mode: 'resolve' | 'amend', note?: TicketClosingNote | null): Partial<Record<keyof ClosingNoteDraft, string>> {
  const problems: Partial<Record<keyof ClosingNoteDraft, string>> = {}
  for (const part of CLOSING_NOTE_PARTS) {
    const value = draft[part.key].trim()
    const mustHave = part.required && (mode === 'resolve' || !!note?.[part.key])
    if (mustHave && !value) problems[part.key] = `${part.label} is required.`
    else if (value.length > CLOSING_NOTE_FIELD_MAX) problems[part.key] = `At most ${CLOSING_NOTE_FIELD_MAX} characters.`
  }
  if (draft.freeText.trim().length > CLOSING_NOTE_FREE_TEXT_MAX) problems.freeText = `At most ${CLOSING_NOTE_FREE_TEXT_MAX} characters.`
  return problems
}

/** Body of `POST /api/v1/tickets/{id}/resolve` (blank optional parts are left out). */
export function resolveRequestBody(draft: ClosingNoteDraft): Record<string, string> {
  const body: Record<string, string> = { issue: draft.issue.trim(), immediateAction: draft.immediateAction.trim() }
  for (const key of ['rootCause', 'longTermAction', 'freeText'] as const) {
    if (draft[key].trim()) body[key] = draft[key].trim()
  }
  return body
}

/**
 * Body of `PATCH /api/v1/tickets/{id}/closing-note`: only the parts that differ from the note (an emptied part is
 * sent as `''`, which clears it). Empty when nothing changed.
 */
export function amendRequestBody(draft: ClosingNoteDraft, note: TicketClosingNote | null | undefined): Record<string, string> {
  const body: Record<string, string> = {}
  const before = closingNoteDraftOf(note)
  for (const key of ['issue', 'immediateAction', 'rootCause', 'longTermAction', 'freeText'] as const) {
    if (draft[key].trim() !== before[key].trim()) body[key] = draft[key].trim()
  }
  return body
}
