import type { H3Event } from 'h3'
import { createError } from 'h3'
import { forwardedForHeaders } from './forwardedFor'
import { rethrowRateLimited } from './backendRateLimit'
import { rethrowBffConfigurationError } from './bffConfigurationError'
import { bffServiceKeyHeaders } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'
import type { TerminalAuthResult } from './terminalAuth'
import { orderTerminalTickets, TERMINAL_TICKET_COMMENT_LIMIT, type TerminalTicketComment, type TerminalTicketView } from './terminalTickets'
import { ticketIsOpen } from '../../shared/ticketStatus'
import { asFetchError } from '../../app/utils/fetchError'
import { parseTerminalTelemetry, type TerminalTelemetry } from '../../app/utils/terminalTelemetry'
import { KIOSK_POLL_TIMEOUT_MS } from './backendError'

/**
 * One ticket of the backend's kiosk station view (`TerminalTicketSummaryDto`). The fields after
 * `createdAt` are those of the round-2 kiosk contract: a backend that does not send one leaves it
 * undefined (unknown), which is not the same as null (known to be empty, e.g. not checked in).
 */
export interface TerminalStationTicket {
  id: string
  ticketNumber?: string | null
  title: string
  status: string
  priority: string
  isLineStop: boolean
  alarmCode?: string | null
  assignedTo?: string | null
  createdAt: string
  description?: string | null
  issueType?: string | null
  createdBy?: string | null
  externalOperatorName?: string | null
  /** When a technician checked in at the station with the ticket's QR code; null: not checked in. */
  qrScannedAt?: string | null
  startedAt?: string | null
  resolvedAt?: string | null
  /** At most 3, newest first. */
  latestComments?: TerminalTicketComment[]
  /** False for the closed statuses; undefined from a backend that does not send it (then read from `status`). */
  isOpen?: boolean
}

/** camelCase or PascalCase field of a backend object; undefined when the backend did not send it. */
function sent(raw: Record<string, unknown>, name: string): unknown {
  const pascal = name.charAt(0).toUpperCase() + name.slice(1)
  if (name in raw) return raw[name]
  return pascal in raw ? raw[pascal] : undefined
}

/** A text field: the string, null when sent empty or null, undefined when not sent at all. */
function sentText(raw: Record<string, unknown>, name: string): string | null | undefined {
  const value = sent(raw, name)
  if (value === undefined) return undefined
  return typeof value === 'string' && value.trim() !== '' ? value : null
}

function parseComments(value: unknown): TerminalTicketComment[] | undefined {
  if (!Array.isArray(value)) return undefined
  return value
    .filter((c): c is Record<string, unknown> => !!c && typeof c === 'object')
    .map(c => ({
      authorName: String(sent(c, 'author') ?? sent(c, 'authorName') ?? ''),
      content: String(sent(c, 'content') ?? ''),
      createdAt: String(sent(c, 'createdAt') ?? '')
    }))
    .filter(c => c.content.trim() !== '')
    .sort((a, b) => (Date.parse(b.createdAt) || 0) - (Date.parse(a.createdAt) || 0))
    .slice(0, TERMINAL_TICKET_COMMENT_LIMIT)
}

/** `GET /api/v1/terminal/stations/{key}` (`TerminalStationDto`). */
export interface TerminalStation {
  id: string
  name: string
  customIdentifier?: string | null
  status?: string | null
  operationalState?: string | null
  /** Round-2 kiosk contract: `Machine.MachineType`, the legacy line/group string, the line group and its name; null when unknown. */
  machineType: string | null
  groupId: string | null
  lineGroupId: string | null
  lineName: string | null
  workstationId: string
  workstationHostname?: string | null
  /**
   * The station's latest real telemetry snapshot (`TerminalStationTelemetryDto`): measurements null until
   * reported, the backend's freshness verdict in `state`. Null without a snapshot or from a backend that
   * does not send the field.
   */
  telemetry: TerminalTelemetry | null
  /** Newest first, at most 20. */
  recentTickets: TerminalStationTicket[]
}

/** Header the backend reads a workstation certificate from (URL-encoded PEM). */
export const WORKSTATION_CERTIFICATE_HEADER = 'X-Heimdall-Workstation-Certificate'

/**
 * The station a workstation kiosk opened, read from the backend with the BFF service key: the
 * workstation is its verified certificate (URL-encoded PEM in `X-Heimdall-Workstation-Certificate`;
 * the backend re-validates it) or, for a token kiosk, its ClientPc (`?clientPcId=`). The backend
 * answers only for stations bound to that workstation, so token and certificate kiosks reach
 * machines and tickets the BFF cache does not hold.
 *
 * `event` is the kiosk's request: the address of its socket goes along as `X-Forwarded-For`
 * (./forwardedFor.ts), so the backend can tell kiosks apart where it counts by address.
 *
 * Returns null when the backend cannot be reached (the caller may fall back to its cache); a
 * backend refusal (401 / 403 / 404, and 429 with its `Retry-After`) keeps its status; a refused service
 * key or a 400 is a server configuration error (500, logged).
 */
export async function fetchTerminalStation(event: H3Event | null | undefined, auth: Pick<TerminalAuthResult, 'clientPcId' | 'certificatePem'>, key: string): Promise<TerminalStation | null> {
  const headers: Record<string, string> = { ...forwardedForHeaders(event), ...bffServiceKeyHeaders() }
  const query: Record<string, string> = {}
  if (auth.certificatePem) headers[WORKSTATION_CERTIFICATE_HEADER] = encodeURIComponent(auth.certificatePem)
  else if (auth.clientPcId) query.clientPcId = auth.clientPcId
  else throw createError({ statusCode: 401, statusMessage: 'The kiosk has no workstation identity.' })

  let raw: any
  try {
    // No retry: ofetch would repeat a GET at once on a 429, 5xx or timeout, so one throttled kiosk poll
    // reached the backend four times (here and in the page) and a hung backend held it for 2 x 8 s. The
    // kiosk polls again on its own, after the server's Retry-After.
    raw = await $fetch<any>(`${backendBaseUrl()}/api/v1/terminal/stations/${encodeURIComponent(key)}`, { headers, query, timeout: KIOSK_POLL_TIMEOUT_MS, retry: 0 })
  } catch (caught) {
    // Rate limited (the backend counts refused station lookups per address): the kiosk waits, it does
    // not fall back to the cache and ask again four seconds later.
    rethrowRateLimited(event, caught)
    // The service key refused, or a request the backend cannot read (400): the BFF's configuration. Not the
    // kiosk's 401 (pairing form) and not "unreachable" (which falls back to the station not being found).
    rethrowBffConfigurationError(caught, 'kiosk station view', { badRequest: true })
    const err = asFetchError(caught)
    const status = Number(err?.response?.status || err?.statusCode || err?.status) || 0
    if (status === 401 || status === 403 || status === 404) {
      throw createError({ statusCode: status, statusMessage: err?.data?.message || (status === 403 ? 'This workstation is not bound to the requested station.' : 'The station could not be opened for this workstation.') })
    }
    console.warn(`[terminal] backend station view failed: ${status || ''} ${err?.message || caught}`)
    return null
  }
  if (!raw || !(raw.id || raw.Id)) return null
  const tickets: any[] = raw.recentTickets ?? raw.RecentTickets ?? []
  return {
    id: String(raw.id ?? raw.Id),
    name: String(raw.name ?? raw.Name ?? ''),
    customIdentifier: raw.customIdentifier ?? raw.CustomIdentifier ?? null,
    status: raw.status ?? raw.Status ?? null,
    operationalState: raw.operationalState ?? raw.OperationalState ?? null,
    machineType: sentText(raw, 'machineType') ?? null,
    groupId: sentText(raw, 'groupId') ?? null,
    lineGroupId: sentText(raw, 'lineGroupId') ?? null,
    lineName: sentText(raw, 'lineName') ?? null,
    workstationId: String(raw.workstationId ?? raw.WorkstationId ?? ''),
    workstationHostname: raw.workstationHostname ?? raw.WorkstationHostname ?? null,
    telemetry: parseTerminalTelemetry(raw.telemetry ?? raw.Telemetry),
    recentTickets: tickets.map(t => ({
      id: String(t.id ?? t.Id),
      ticketNumber: t.ticketNumber ?? t.TicketNumber ?? null,
      title: String(t.title ?? t.Title ?? ''),
      status: String(t.status ?? t.Status ?? ''),
      priority: String(t.priority ?? t.Priority ?? ''),
      isLineStop: Boolean(t.isLineStop ?? t.IsLineStop),
      alarmCode: t.alarmCode ?? t.AlarmCode ?? null,
      assignedTo: t.assignedTo ?? t.AssignedTo ?? null,
      createdAt: String(t.createdAt ?? t.CreatedAt ?? ''),
      description: sentText(t, 'description'),
      issueType: sentText(t, 'issueType'),
      createdBy: sentText(t, 'createdBy'),
      externalOperatorName: sentText(t, 'externalOperatorName'),
      qrScannedAt: sentText(t, 'qrScannedAt'),
      startedAt: sentText(t, 'startedAt'),
      resolvedAt: sentText(t, 'resolvedAt'),
      latestComments: parseComments(sent(t, 'latestComments')),
      isOpen: typeof sent(t, 'isOpen') === 'boolean' ? sent(t, 'isOpen') as boolean : undefined
    }))
  }
}

/**
 * The kiosk's ticket list from the backend's station view: its open tickets, then the newest closed ones
 * up to `limit` ({@link orderTerminalTickets}), with what the read-only ticket view shows taken from the
 * view itself (description, check-in, comments, ...). No BFF cache: the station view names no
 * organisation, so the cache cannot be searched in the right partition. A field the backend does not
 * send stays unknown (`qrScannedAt` undefined reads "Unknown", null "Not checked in"); `isOpen` then
 * follows the status.
 */
export function terminalTicketsFromStation(station: TerminalStation, limit: number): TerminalTicketView[] {
  return orderTerminalTickets(station.recentTickets.map(t => ({
    id: t.id,
    ticketNumber: t.ticketNumber || '',
    title: t.title,
    status: t.status,
    priority: t.priority,
    createdAt: t.createdAt,
    description: t.description ?? '',
    isLineStop: t.isLineStop,
    errorCode: t.alarmCode || undefined,
    issueType: t.issueType ?? undefined,
    reportedByUserName: t.externalOperatorName || t.createdBy || undefined,
    assignedTechnicianName: t.assignedTo || undefined,
    qrScannedAt: t.qrScannedAt,
    startedAt: t.startedAt,
    resolvedAt: t.resolvedAt,
    isOpen: t.isOpen ?? ticketIsOpen(t.status),
    comments: t.latestComments ?? []
  })), limit)
}
