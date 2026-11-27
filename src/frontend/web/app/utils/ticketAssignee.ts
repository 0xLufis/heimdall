/**
 * The ticket mappers (`RestFallbackMaintenanceProvider`, `HeimdallSignalRMaintenanceProvider`) and older seed data
 * write the English word "Unassigned" into `assignedTechnicianName` for a ticket without an assignee. It is a
 * sentinel, not a name: shown as the translated "unassigned" text and never treated as a person.
 */
export const UNASSIGNED_SENTINEL = 'Unassigned'

/** The assignee's name, or '' when there is none (empty or the {@link UNASSIGNED_SENTINEL}). */
export function assigneeName(name: string | null | undefined): string {
  const value = name?.trim() ?? ''
  return value === UNASSIGNED_SENTINEL ? '' : value
}
