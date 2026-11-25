import { defineEventHandler, getRouterParam, createError } from 'h3'
import { requireTerminalAuth, assertTerminalStationAccess, STATION_BOUND_METHODS } from '../../../utils/terminalAuth'
import { machinesStore, type MachineEntity, type MachineOperationalStatus } from '../../../utils/machinesStore'
import { isGuid, listCachedTickets, UNASSIGNED_ORGANIZATION } from '../../../utils/ticketsStore'
import { loadTicketsForCaller, ticketCallerFor } from '../../../utils/ticketAccess'
import { TERMINAL_TICKET_LIMIT, terminalTicketsForStation } from '../../../utils/terminalTickets'
import { fetchTerminalStation, terminalTicketsFromStation, type TerminalStation } from '../../../utils/terminalBackend'
import { backendAuthHeaders } from '../../../utils/backendProxy'
import { forwardedForHeaders } from '../../../utils/forwardedFor'
import { backendBaseUrl } from '../../../utils/backendBaseUrl'
import { KIOSK_POLL_TIMEOUT_MS } from '../../../utils/backendError'

/**
 * The ticket list behind a kiosk poll (operator session, dev methods): bounded and not retried, like the station
 * reads above, and only the station's tickets (GET api/v1/tickets?stationId=, within the caller's tenant). The list
 * is still narrowed here (an older backend ignores the filter; BFF-only and cached tickets are not filtered by it);
 * an unanswered read falls back to the cache.
 */
const KIOSK_TICKET_READ = { timeoutMs: KIOSK_POLL_TIMEOUT_MS, retry: 0 }

/** The station as the kiosk view reads it; `status` null when the source does not say (never assumed active). */
type KioskMachine = Omit<MachineEntity, 'status'> & { status?: MachineOperationalStatus | string | null, lineName?: string | null }

/** A backend-only station (not in the BFF fleet cache) in the shape the kiosk view reads. */
function machineFromStation(station: TerminalStation): KioskMachine {
  return {
    id: station.id,
    name: station.name,
    customIdentifier: station.customIdentifier || '',
    status: station.status ? String(station.status).toLowerCase() : null,
    machineType: station.machineType ?? undefined,
    groupId: station.groupId ?? undefined,
    lineGroupId: station.lineGroupId ?? undefined,
    lineName: station.lineName,
    controllers: []
  }
}

export default defineEventHandler(async (event) => {
  // Decoded once here (h3 hands the raw, percent-encoded path segment over); encoded once again for
  // the backend below. Without the decode "PRÉS-01" or "LINE 1-OP10" reached the backend as
  // "PR%C3%89S-01" / "LINE%201-OP10" and were never found.
  const id = getRouterParam(event, 'id', { decode: true })
  if (!id) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Machine identifier is required.'
    })
  }

  // Workstation authentication (operator session, workstation certificate via the trusted proxy, or workstation token)
  const terminalAuth = await requireTerminalAuth(event)

  // Workstation kiosks (certificate / token) read the station through the backend's kiosk view
  // (BFF service key + workstation identity): it answers only for stations bound to the
  // workstation and includes backend-only machines and their newest tickets. Null: unreachable.
  const station = STATION_BOUND_METHODS.has(terminalAuth.method) ? await fetchTerminalStation(event, terminalAuth, id) : null

  // The backend is authoritative: a workstation kiosk's station is the one its station view answered
  // (binding checked by the backend). The BFF's demo fleet exists only in explicit dev mode
  // (machinesStore.ts) and is the last resort there, so a demo station never shadows a real one.
  let machine: KioskMachine | undefined = station ? machineFromStation(station) : undefined

  // An operator session reads the station from the backend as itself. The dev methods (bypass, demo
  // token; never in production builds) read it without credentials, which the Development backend
  // serves as its dev administrator. Without this every database station answered 404 in dev unless
  // the browser also had a dashboard session, and the kiosk showed its pairing form.
  const devMethod = terminalAuth.method === 'dev-bypass' || terminalAuth.method === 'dev-token'
  if (!machine && (terminalAuth.method === 'session' || devMethod)) {
    try {
      // Never the raw client headers (cookie jar, a client-chosen X-Organization-Id, a workstation
      // token): an operator session forwards its bearer and the session's organisation only.
      const headers = devMethod ? forwardedForHeaders(event) : await backendAuthHeaders(event)
      // Same poll path as the station view: no automatic retry, and bounded (the kiosk polls again itself).
      const backendMachine: KioskMachine | null = await $fetch<KioskMachine>(`${backendBaseUrl()}/api/v1/machine/${encodeURIComponent(id)}`, {
        headers,
        timeout: KIOSK_POLL_TIMEOUT_MS,
        retry: 0
      })
      if (backendMachine) {
        machine = backendMachine
      }
    } catch (error: any) {
      // Backend unavailable or machine not in database; logged so a failing lookup is not just a silent 404.
      if (error?.statusCode !== 404) console.warn('[terminal] backend machine lookup failed', id, error?.statusCode ?? '', error?.message ?? error)
    }
  }

  // Dev and demo stacks only: a station of the BFF's demo fleet (empty outside explicit dev mode).
  machine ??= machinesStore.getMachineById(id)

  if (!machine) {
    throw createError({
      statusCode: 404,
      statusMessage: `Machine station with ID or Identifier "${id}" was not found.`
    })
  }

  // A certificate-authenticated workstation only opens stations bound to its controller.
  assertTerminalStationAccess(terminalAuth, id, machine.id, machine.customIdentifier)

  // The station's latest real telemetry: the snapshot the backend's kiosk view reports for workstation
  // kiosks (values null until the PLC reported them, the backend's freshness verdict in `state`). An
  // operator session or a dev kiosk has no such view: null here, and the page shows what the live
  // telemetry stream (maintenance hub, session only) reports. Never a generated value.
  const telemetry = station?.telemetry ?? null

  // Strictly read-only recent tickets for this station, with what the kiosk's read-only ticket view shows.
  // A workstation kiosk lists the backend's station view, which carries that itself (description,
  // check-in, latest comments); the BFF cache is not asked (the view names no organisation to search).
  // An operator session reads as itself (backend tenant filter). The dev methods read the backend list
  // without credentials (dev administrator), scoped to the station's organisation; a dev-fleet station
  // without a station view uses the cache.
  let recentTickets
  if (station) {
    recentTickets = terminalTicketsFromStation(station, TERMINAL_TICKET_LIMIT)
  } else {
    const stationScope = { organizationId: machine.organizationId ?? UNASSIGNED_ORGANIZATION, unscoped: false }
    // A backend station (machine id): the backend lists its tickets only. A dev-fleet station has no backend id.
    const ticketRead = isGuid(machine.id) ? { ...KIOSK_TICKET_READ, stationId: machine.id } : KIOSK_TICKET_READ
    const stationTickets = terminalAuth.method === 'session'
      ? (await loadTicketsForCaller(await ticketCallerFor(event), ticketRead)).tickets
      : devMethod
        ? (await loadTicketsForCaller({ scope: stationScope, headers: forwardedForHeaders(event) }, ticketRead)).tickets
        : listCachedTickets(stationScope)
    recentTickets = terminalTicketsForStation(stationTickets, machine)
  }

  return {
    machine: {
      id: machine.id,
      name: machine.name,
      displayName: machine.displayName || machine.name,
      customIdentifier: machine.customIdentifier,
      // Known values only: these go into the station QR code's mobile report and steer the technician
      // suggestion there, so an invented type or line would route a report to the wrong people.
      machineType: machine.machineType || null,
      groupId: machine.groupId || null,
      lineGroupId: machine.lineGroupId || null,
      lineName: machine.lineName || null,
      status: machine.status ?? null,
      controllers: machine.controllers || [],
      responsibleTeams: machine.responsibleTeams || []
    },
    telemetry,
    recentTickets,
    workstation: {
      terminalMode: 'TouchscreenKiosk',
      authenticatedVia: terminalAuth.method === 'client-certificate'
        ? 'X509Certificate'
        : terminalAuth.method === 'session'
          ? 'OperatorSession'
          : terminalAuth.method === 'dev-bypass' ? 'DevBypass' : 'WorkstationToken',
      permissions: ['read:machine_status', 'read:telemetry', 'write:terminal_ticket'],
      readOnly: true,
      ...(station ? { workstationId: station.workstationId, workstationHostname: station.workstationHostname } : {})
    }
  }
})
