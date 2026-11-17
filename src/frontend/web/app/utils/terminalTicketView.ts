/**
 * A station ticket as the kiosk receives it from GET /api/terminal/machine/:id (read-only projection,
 * see server/utils/terminalTickets.ts).
 */
export interface TerminalTicket {
  id: string
  ticketNumber: string
  title: string
  status: string
  priority: string
  category?: string
  createdAt: string
  updatedAt?: string
  description?: string
  isLineStop?: boolean
  /** False for Closed / Resolved; the BFF lists open tickets first. */
  isOpen?: boolean
  errorCode?: string
  issueType?: string
  reportedByUserName?: string
  assignedTechnicianName?: string
  /**
   * When a technician checked in at the station by scanning the ticket's QR code; null when nobody has,
   * absent when the server does not know.
   */
  qrScannedAt?: string | null
  /** When work started / the ticket was resolved; null when not (yet), absent when unknown. */
  startedAt?: string | null
  resolvedAt?: string | null
  pendingReason?: string
  comments?: { authorName: string; content: string; createdAt: string }[]
}

/** The kiosk's station, as far as a QR code needs it. */
export interface TerminalStation {
  id?: string
  name?: string
  displayName?: string
  customIdentifier?: string
  /** Null when the server does not know it (the QR code then carries none). */
  machineType?: string | null
  groupId?: string | null
}

/**
 * The "Technician on site" line: the check-in time, "Not checked in" when the server says nobody has, and
 * "Unknown" when it does not say (a station view without the field must not claim nobody came).
 */
export function terminalCheckInLabel(qrScannedAt: string | null | undefined): string {
  if (qrScannedAt === null) return 'Not checked in'
  return formatTerminalTime(qrScannedAt) || 'Unknown'
}

/** Short local date and time for kiosk labels; empty for a missing or invalid timestamp. */
export function formatTerminalTime(iso?: string | null): string {
  if (!iso) return ''
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return ''
  return date.toLocaleString('en-GB', { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit', hour12: false })
}

export function terminalPriorityClass(priority?: string): string {
  switch (priority) {
    case 'Critical': return 'bg-red-950 text-red-300 border-red-500/40'
    case 'High': return 'bg-orange-950 text-orange-300 border-orange-500/40'
    case 'Medium': return 'bg-amber-950 text-amber-300 border-amber-500/40'
    default: return 'bg-slate-800 text-slate-300 border-slate-600'
  }
}
