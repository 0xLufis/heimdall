import { defineEventHandler, getRouterParam, createError } from 'h3'
import { requireTerminalAuth, assertTerminalStationAccess, STATION_BOUND_METHODS } from '../../../utils/terminalAuth'
import { machinesStore, type MachineEntity, type MachineOperationalStatus } from '../../../utils/machinesStore'
import { listCachedTickets, UNASSIGNED_ORGANIZATION } from '../../../utils/ticketsStore'
import { loadTicketsForCaller, ticketCallerFor } from '../../../utils/ticketAccess'
import { TERMINAL_TICKET_LIMIT, terminalTicketsForStation } from '../../../utils/terminalTickets'
import { fetchTerminalStation, terminalTicketsFromStation, type TerminalStation } from '../../../utils/terminalBackend'
import { backendAuthHeaders } from '../../../utils/backendProxy'
import { forwardedForHeaders } from '../../../utils/forwardedFor'
import { backendBaseUrl } from '../../../utils/backendBaseUrl'

/** A backend-only station (not in the BFF fleet cache) in the shape the kiosk view reads. */
function machineFromStation(station: TerminalStation): MachineEntity {
  return {
    id: station.id,
    name: station.name,
    customIdentifier: station.customIdentifier || '',
    status: (String(station.status || 'active').toLowerCase() as MachineOperationalStatus),
    controllers: []
  }
}

export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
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

  // Retrieve machine from store (or backend fallback)
  let machine = machinesStore.getMachineById(id) ?? (station ? machineFromStation(station) : undefined)

  // Backend stations are not in the BFF fleet cache: an operator session reads them as itself. The dev
  // methods (bypass, demo token; never in production builds) read them without credentials, which the
  // Development backend serves as its dev administrator. Without this every database station answered
  // 404 in dev unless the browser also had a dashboard session, and the kiosk showed its pairing form.
  const devMethod = terminalAuth.method === 'dev-bypass' || terminalAuth.method === 'dev-token'
  if (!machine && (terminalAuth.method === 'session' || devMethod)) {
    try {
      // Never the raw client headers (cookie jar, a client-chosen X-Organization-Id, a workstation
      // token): an operator session forwards its bearer and the session's organisation only.
      const headers = devMethod ? forwardedForHeaders(event) : await backendAuthHeaders(event)
      const backendMachine: NonNullable<typeof machine> | null = await $fetch<NonNullable<typeof machine>>(`${backendBaseUrl()}/api/v1/machine/${encodeURIComponent(id)}`, {
        headers
      })
      if (backendMachine) {
        machine = backendMachine
      }
    } catch (error: any) {
      // Backend unavailable or machine not in database; logged so a failing lookup is not just a silent 404.
      if (error?.statusCode !== 404) console.warn('[terminal] backend machine lookup failed', id, error?.statusCode ?? '', error?.message ?? error)
    }
  }

  if (!machine) {
    throw createError({
      statusCode: 404,
      statusMessage: `Machine station with ID or Identifier "${id}" was not found.`
    })
  }

  // A certificate-authenticated workstation only opens stations bound to its controller.
  assertTerminalStationAccess(terminalAuth, id, machine.id, machine.customIdentifier)

  // Generate live PLC telemetry for this terminal
  const isOperational = machine.status === 'active'
  const isMaintenance = machine.status === 'maintenance'
  const plcState = isOperational ? 'RUN' : (isMaintenance ? 'MAINT' : 'STOP')

  const now = new Date()
  const liveTelemetry = {
    plcState,
    heartbeatTimestamp: now.toISOString(),
    cycleTimeMs: isOperational ? Number((1200 + (Math.sin(now.getTime() / 10000) * 150)).toFixed(1)) : 0,
    spindleSpeedRpm: isOperational ? Math.round(11800 + Math.random() * 400) : 0,
    spindleTemperatureC: isOperational ? Number((42.5 + Math.random() * 5).toFixed(1)) : 22.0,
    vibrationEnvelopeMmS: isOperational ? Number((1.12 + Math.random() * 0.4).toFixed(2)) : 0.05,
    hydraulicPressureBar: isOperational ? Number((148.0 + Math.random() * 6).toFixed(1)) : 0.0,
    productionCount: 4890,
    partDefectCount: 3,
    feedRatePercentage: isOperational ? 100 : 0
  }

  // Strictly read-only recent tickets for this station, with what the kiosk's read-only ticket view shows.
  // An operator session reads as itself (backend tenant filter); a workstation kiosk sees the station's
  // organisation (global and unassigned-at-this-station tickets when the station has none).
  // A workstation kiosk lists the backend's station view (the cache fills descriptions and comments).
  // The dev methods read the backend list without credentials (dev administrator), scoped to the station's organisation.
  const stationScope = { organizationId: machine.organizationId ?? UNASSIGNED_ORGANIZATION, unscoped: false }
  const stationTickets = terminalAuth.method === 'session'
    ? (await loadTicketsForCaller(await ticketCallerFor(event))).tickets
    : devMethod
      ? (await loadTicketsForCaller({ scope: stationScope, headers: forwardedForHeaders(event) })).tickets
      : listCachedTickets(stationScope)
  const cachedTickets = terminalTicketsForStation(stationTickets, machine)
  const recentTickets = station ? terminalTicketsFromStation(station, cachedTickets, TERMINAL_TICKET_LIMIT) : cachedTickets

  return {
    machine: {
      id: machine.id,
      name: machine.name,
      displayName: machine.displayName || machine.name,
      customIdentifier: machine.customIdentifier,
      machineType: machine.machineType || 'General Industrial',
      groupId: machine.groupId || 'Line 1',
      status: machine.status,
      controllers: machine.controllers || [],
      responsibleTeams: machine.responsibleTeams || []
    },
    telemetry: liveTelemetry,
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
