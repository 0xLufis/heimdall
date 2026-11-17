import type { H3Event } from 'h3'
import { createError } from 'h3'
import { forwardedForHeaders } from './forwardedFor'
import { rethrowRateLimited } from './backendRateLimit'
import { bffServiceKeyHeaders } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'
import type { TerminalAuthResult } from './terminalAuth'
import type { TerminalTicketView } from './terminalTickets'
import { asFetchError } from '../../app/utils/fetchError'
import { parseTerminalTelemetry, type TerminalTelemetry } from '../../app/utils/terminalTelemetry'

/** One ticket of the backend's kiosk station view (`TerminalTicketSummaryDto`). */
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
}

/** `GET /api/v1/terminal/stations/{key}` (`TerminalStationDto`). */
export interface TerminalStation {
  id: string
  name: string
  customIdentifier?: string | null
  status?: string | null
  operationalState?: string | null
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
 * backend refusal (401 / 403 / 404, and 429 with its `Retry-After`) keeps its status.
 */
export async function fetchTerminalStation(event: H3Event | null | undefined, auth: Pick<TerminalAuthResult, 'clientPcId' | 'certificatePem'>, key: string): Promise<TerminalStation | null> {
  const headers: Record<string, string> = { ...forwardedForHeaders(event), ...bffServiceKeyHeaders() }
  const query: Record<string, string> = {}
  if (auth.certificatePem) headers[WORKSTATION_CERTIFICATE_HEADER] = encodeURIComponent(auth.certificatePem)
  else if (auth.clientPcId) query.clientPcId = auth.clientPcId
  else throw createError({ statusCode: 401, statusMessage: 'The kiosk has no workstation identity.' })

  let raw: any
  try {
    raw = await $fetch<any>(`${backendBaseUrl()}/api/v1/terminal/stations/${encodeURIComponent(key)}`, { headers, query, timeout: 8000 })
  } catch (caught) {
    // Rate limited (the backend counts refused station lookups per address): the kiosk waits, it does
    // not fall back to the cache and ask again four seconds later.
    rethrowRateLimited(event, caught)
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
      createdAt: String(t.createdAt ?? t.CreatedAt ?? '')
    }))
  }
}

/**
 * The kiosk's ticket list from the backend's station view, at most `limit`; a cached BFF view of the
 * same ticket (description, comments, QR pickup) fills what the summary lacks.
 */
export function terminalTicketsFromStation(station: TerminalStation, cached: TerminalTicketView[], limit: number): TerminalTicketView[] {
  const byId = new Map(cached.map(t => [t.id, t]))
  return station.recentTickets.slice(0, limit).map((t) => {
    const extra = byId.get(t.id)
    return {
      ...(extra ?? { description: '', comments: [] }),
      id: t.id,
      ticketNumber: t.ticketNumber || extra?.ticketNumber || '',
      title: t.title,
      status: t.status,
      priority: t.priority,
      createdAt: t.createdAt,
      isLineStop: t.isLineStop,
      errorCode: t.alarmCode || extra?.errorCode || undefined,
      assignedTechnicianName: t.assignedTo || extra?.assignedTechnicianName || undefined,
      pendingReason: t.status === 'Pending' ? extra?.pendingReason : undefined
    }
  })
}
