import type { MaintenanceTicket } from './ticketsStore'
import { ticketIsOpen } from '../../shared/ticketStatus'

/** How many of its station's tickets a kiosk lists, at least: every open one is listed beyond it. */
export const TERMINAL_TICKET_LIMIT = 5
/** How many of a ticket's latest comments the kiosk's read-only ticket view shows. */
export const TERMINAL_TICKET_COMMENT_LIMIT = 3

export interface TerminalTicketComment {
  authorName: string
  content: string
  createdAt: string
}

/**
 * What a station kiosk may show of a ticket. The kiosk is a workstation, not a user, and only reads:
 * no user ids, attachments or escalation internals leave the BFF.
 */
export interface TerminalTicketView {
  id: string
  ticketNumber: string
  title: string
  status: string
  priority: string
  category?: string
  createdAt: string
  updatedAt?: string
  description: string
  isLineStop: boolean
  /** False for Closed and Resolved: the kiosk lists open tickets as its active dispatches. */
  isOpen: boolean
  errorCode?: string
  issueType?: string
  reportedByUserName?: string
  assignedTechnicianName?: string
  /**
   * When a technician checked in at the station by scanning the ticket's QR code (QR pickup); null when
   * nobody has, undefined when the source does not say (the kiosk then shows "Unknown").
   */
  qrScannedAt?: string | null
  /** When work started / the ticket was resolved; null when not (yet), undefined when unknown. */
  startedAt?: string | null
  resolvedAt?: string | null
  /** Only while the ticket is Pending. */
  pendingReason?: string
  /** Newest first, at most TERMINAL_TICKET_COMMENT_LIMIT. */
  comments: TerminalTicketComment[]
}

/** A time the source knows: the timestamp, null when known to be unset, undefined when not known. */
function knownTime(value: string | null | undefined): string | null | undefined {
  if (value === undefined) return undefined
  return value || null
}

export function toTerminalTicketView(ticket: MaintenanceTicket): TerminalTicketView {
  const comments = [...(ticket.comments ?? [])]
    .filter(c => typeof c.content === 'string' && c.content.trim().length > 0)
    .sort((a, b) => (Date.parse(b.createdAt) || 0) - (Date.parse(a.createdAt) || 0))
    .slice(0, TERMINAL_TICKET_COMMENT_LIMIT)
    .map(c => ({ authorName: c.authorName, content: c.content, createdAt: c.createdAt }))

  return {
    id: ticket.id,
    ticketNumber: ticket.ticketNumber,
    title: ticket.title,
    status: ticket.status,
    priority: ticket.priority,
    category: ticket.category,
    createdAt: ticket.createdAt,
    updatedAt: ticket.updatedAt,
    description: ticket.description ?? '',
    isLineStop: ticket.isLineStop === true,
    isOpen: ticketIsOpen(ticket.status),
    errorCode: ticket.errorCode || undefined,
    issueType: ticket.issueType || undefined,
    reportedByUserName: ticket.reportedByUserName || undefined,
    assignedTechnicianName: ticket.assignedTechnicianName || undefined,
    qrScannedAt: knownTime(ticket.qrScannedAt),
    startedAt: knownTime(ticket.startedAt),
    resolvedAt: knownTime(ticket.resolvedAt),
    pendingReason: ticket.status === 'Pending' && ticket.pendingReason && ticket.pendingReason !== 'None'
      ? ticket.pendingReason
      : undefined,
    comments
  }
}

const newestFirst = (a: { createdAt: string }, b: { createdAt: string }) =>
  (Date.parse(b.createdAt) || 0) - (Date.parse(a.createdAt) || 0)

/**
 * The tickets a kiosk lists: every open one (line stops first, then newest first), then the newest closed
 * ones up to `limit` in all. An old open ticket (a line stop raised at shift start) must not drop out of
 * the list because newer tickets were raised and closed since.
 */
export function orderTerminalTickets<T extends { isOpen: boolean, isLineStop: boolean, createdAt: string }>(tickets: T[], limit = TERMINAL_TICKET_LIMIT): T[] {
  const open = tickets.filter(t => t.isOpen).sort((a, b) => Number(b.isLineStop) - Number(a.isLineStop) || newestFirst(a, b))
  const closed = tickets.filter(t => !t.isOpen).sort(newestFirst)
  return [...open, ...closed.slice(0, Math.max(0, limit - open.length))]
}

/**
 * The tickets a kiosk lists for its station ({@link orderTerminalTickets}). A ticket belongs to the
 * station by id, custom identifier or name; empty values never match, so a ticket without a station is
 * not shown on a kiosk whose machine lacks a custom identifier.
 */
export function terminalTicketsForStation(
  tickets: MaintenanceTicket[],
  machine: { id?: string; name?: string; customIdentifier?: string }
): TerminalTicketView[] {
  const stationKeys = [machine.id, machine.customIdentifier].filter((k): k is string => !!k)
  return orderTerminalTickets(tickets
    .filter(t =>
      (!!t.stationId && stationKeys.includes(t.stationId)) ||
      (!!machine.name && t.stationName === machine.name))
    .map(toTerminalTicketView))
}

/** What the kiosk reports; the backend clips the texts and picks defaults. */
export interface TerminalTicketFields {
  stationId: string
  title?: string
  description?: string
  category?: string
  errorCode?: string
  /** Optional numeric error code / catalog revision / definition version (the backend resolves the error definition). */
  errorNumber?: number
  catalogVersion?: number
  errorVersion?: number
  priority?: string
  isLineStop: boolean
  operatorName?: string
}

/**
 * The ticket description the kiosk sends: the fault preset's text and the operator's typed note, both
 * when both are given (the backend has no separate field for the note). Undefined when neither is.
 */
export function terminalTicketDescription(presetDescription: unknown, operatorNote: unknown): string | undefined {
  const text = (value: unknown) => (typeof value === 'string' ? value.trim() : '')
  const preset = text(presetDescription)
  const note = text(operatorNote)
  if (!note) return preset || undefined
  return preset ? `${preset}\n\nOperator note: ${note}` : `Operator note: ${note}`
}

/** A positive integer from a request body field, else undefined. */
export function optionalPositiveInt(value: unknown): number | undefined {
  const n = typeof value === 'string' && value.trim() !== '' ? Number(value) : value
  return typeof n === 'number' && Number.isInteger(n) && n >= 0 ? n : undefined
}

/**
 * `POST /api/v1/terminal/tickets` body for a workstation kiosk: the verified certificate (the
 * backend re-validates it against the trust store) or, for a token kiosk, the ClientPc its token is
 * bound to. The backend creates the ticket only for a station bound to that workstation.
 */
export function workstationTicketRequest(
  workstation: { certificatePem?: string; clientPcId?: string },
  fields: TerminalTicketFields
): Record<string, unknown> {
  const identity = workstation.certificatePem
    ? { certificatePem: workstation.certificatePem }
    : { clientPcId: workstation.clientPcId }
  return { ...identity, ...fields }
}
