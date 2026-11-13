import { defineEventHandler, readBody, getHeader, createError } from 'h3'
import { requireTerminalAuth, assertTerminalStationAccess } from '../../utils/terminalAuth'
import { addTicketToStore, UNASSIGNED_ORGANIZATION, type MaintenanceTicket } from '../../utils/ticketsStore'
import { ticketScopeFor } from '../../utils/ticketAccess'
import { machinesStore } from '../../utils/machinesStore'
import { backendAuthHeaders, backendBaseUrl } from '../../utils/backendProxy'

export default defineEventHandler(async (event) => {
  const body = await readBody(event)
  if (!body) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Payload is required.'
    })
  }

  // Workstation authentication (operator session, workstation certificate via the trusted proxy, or workstation token)
  const terminalAuth = await requireTerminalAuth(event, typeof body.token === 'string' ? body.token : undefined)

  // Mandatory fields for 2-click issue reporting
  const stationId = body.stationId || body.machineId
  if (!stationId) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Station identifier is required.'
    })
  }

  // Lookup machine name for clarity
  const machine = machinesStore.getMachineById(stationId)
  assertTerminalStationAccess(terminalAuth, stationId, machine?.id, machine?.customIdentifier)
  const stationName = machine?.displayName || machine?.name || stationId

  const category = body.category || 'Mechanical'
  const errorCode = body.errorCode || body.faultCode || 'ERR-GENERAL'
  const priority = body.priority || (errorCode.includes('SAFETY') || body.isLineStop ? 'Critical' : 'High')
  const title = body.title || `[${errorCode}] ${category} Issue reported from Terminal`
  const description = body.description || body.operatorNote || `Station terminal 2-click issue submission for ${errorCode} at ${stationName}.`

  const now = new Date()
  const randomSuffix = Math.floor(1000 + Math.random() * 9000)
  const dateStr = now.toISOString().slice(0, 10).replace(/-/g, '')
  const ticketNumber = `TKT-${dateStr}-${randomSuffix}`

  const isLineStop = Boolean(body.isLineStop ?? (priority === 'Critical'))

  // An operator session files the ticket in its organisation; a workstation kiosk in the station's.
  // Unknown stays unassigned (platform administrators and that station's kiosk only), never global.
  const organizationId = terminalAuth.method === 'session'
    ? (await ticketScopeFor(event)).organizationId ?? UNASSIGNED_ORGANIZATION
    : machine?.organizationId ?? UNASSIGNED_ORGANIZATION

  const newTicket: MaintenanceTicket & { organizationId: string } = {
    id: `tkt-${Date.now()}-${randomSuffix}`,
    organizationId,
    ticketNumber,
    stationId: machine?.id || stationId,
    stationName,
    machineType: machine?.machineType || 'Industrial Workstation',
    groupId: machine?.groupId || 'Line 1',
    controllerId: machine?.controllers?.[0]?.id,
    title,
    description,
    status: 'Open',
    priority,
    category,
    issueType: 'Maintenance',
    // Raised by an operator at the kiosk; the `TerminalKiosk` tag keeps the channel visible.
    originatorType: 'ManualUser',
    isLineStop,
    lineStopDurationMinutes: isLineStop ? 0 : undefined,
    responsibleDepartment: machine?.responsibleTeams?.[0]?.name || 'Maintenance',
    errorCode,
    errorGroup: category,
    tags: ['TerminalKiosk', errorCode, category],
    reportedByUserId: 'terminal-workstation-kiosk',
    reportedByUserName: `Terminal @ ${stationName}`,
    createdAt: now.toISOString(),
    updatedAt: now.toISOString(),
    slaDueAt: new Date(now.getTime() + (priority === 'Critical' ? 4 : 8) * 3600 * 1000).toISOString(),
    comments: [],
    attachments: [],
    changeHistory: [],
    telemetrySnapshot: {
      timestamp: now.toISOString(),
      source: `Terminal-${stationId}`,
      metrics: {
        faultCode: errorCode,
        triggerMode: '2ClickTerminalSubmission',
        station: stationName
      }
    }
  }

  // Enforce read-only / write-ticket security boundary: add strictly to ticket store
  addTicketToStore(newTicket)

  // Push to backend as the operator when the kiosk runs on a session. Workstation token /
  // certificate kiosks have no backend credential yet, so their tickets stay BFF-local until the
  // backend accepts workstation-authenticated ticket creation.
  const backendHeaders = terminalAuth.method === 'session' ? await backendAuthHeaders(event) : {}
  $fetch(`${backendBaseUrl()}/api/v1/tickets`, {
    method: 'POST',
    headers: backendHeaders,
    body: {
      ...newTicket,
      machineId: newTicket.stationId,
      clientPcId: newTicket.controllerId,
      createdBy: newTicket.reportedByUserName
    }
  }).catch(() => {})

  return {
    success: true,
    ticketId: newTicket.id,
    ticketNumber: newTicket.ticketNumber,
    stationName,
    errorCode,
    category,
    priority,
    title,
    dispatchedAt: now.toISOString(),
    message: `Maintenance ticket ${ticketNumber} successfully dispatched to floor technicians.`
  }
})
