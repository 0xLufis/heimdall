/**
 * Display helpers for a ticket's change history (`changeHistory`, written by the BFF and by the backend's
 * `TicketAuditTrail`). Most entries name a ticket property (`status`, `priority`, ...); the backend also writes
 * entries for task links (`TicketTaskLinkService`): `linkedTask` (old value: the unlinked task key, new value: the
 * linked one) and `linkedTaskBlocksClosure` (`blocking` / `not blocking`).
 */

const FIELD_LABELS: Record<string, string> = {
  linkedTask: 'linked task',
  linkedTaskBlocksClosure: 'linked task blocks closure'
}

/** The label of a history entry's field (the field name itself when it has no label). */
export function historyFieldLabel(field: string | null | undefined): string {
  if (!field) return 'change'
  return FIELD_LABELS[field] ?? field
}

/** A history value as text; a missing value (a task linked or unlinked, a field set for the first time) is "none". */
export function historyValueText(value: unknown): string {
  if (value === null || value === undefined || value === '') return 'none'
  return typeof value === 'string' ? value : String(value)
}
