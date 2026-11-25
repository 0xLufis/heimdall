import { defineEventHandler, readBody, createError } from 'h3'
import type { H3Event } from 'h3'
import { evaluateInfraAlert, evaluateInfraAlertOnBackend, clearDedupWindow, type InfraAlert } from '../../../utils/infraAlertAutoTicketing'
import { UNASSIGNED_ORGANIZATION, mapBackendTicketToStore, upsertTicketInStore } from '../../../utils/ticketsStore'
import { ticketScopeFor } from '../../../utils/ticketAccess'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'
import { backendMachineIdFor, raiseMachineTicket } from '../../../utils/machineRaisedTickets'
import { asFetchError } from '../../../../app/utils/fetchError'

/** True when the backend returns the machine to this caller (its tenant filter); 404 means another tenant's or none. */
async function callerSeesMachine(event: H3Event, machineId: string): Promise<boolean> {
  try {
    await backendFetch(event, `Machine/${machineId}`)
    return true
  } catch (caught) {
    const err = asFetchError(caught)
    if (err?.statusCode === 404) return false
    throw caught
  }
}

/**
 * Infrastructure-monitor integration: raises (or deduplicates) a ticket for an infrastructure
 * alert. An alert on a machine the backend knows (and returns to the caller) becomes a backend
 * machine-raised ticket (`POST /api/v1/tickets/machine-raised` with the BFF service key; backend
 * delegation assigns it, the backend numbers it); a host the backend does not know as a machine
 * still gets a BFF-only ticket. Raising monitor tickets is endpoint configuration (EndpointConfigManagement); clearing the
 * dedup window is SystemAdministration. Both used to need only a session.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'EndpointConfigManagement')
  const body = await readBody(event)
  if (!body || !body.alertType) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Alert type is required for infrastructure alert evaluation.'
    })
  }

  if (body.clearDedupWindow === true) {
    await requirePolicy(event, 'SystemAdministration')
    clearDedupWindow()
    return { success: true, message: 'Deduplication window cleared.' }
  }

  const alert: InfraAlert = {
    alertType: body.alertType,
    machineIdentifier: body.machineIdentifier || body.hostname || 'UNKNOWN',
    hostname: body.hostname || body.machineIdentifier || 'UNKNOWN',
    severity: body.severity || 'High',
    message: body.message || `Infrastructure alert: ${body.alertType}`,
    metricValue: body.metricValue,
    thresholdValue: body.thresholdValue,
    detectedAt: body.detectedAt || new Date().toISOString()
  }

  const organizationId = (await ticketScopeFor(event)).organizationId ?? UNASSIGNED_ORGANIZATION
  const machineId = backendMachineIdFor(alert.machineIdentifier, alert.hostname)
  if (machineId && !(await callerSeesMachine(event, machineId))) {
    throw createError({ statusCode: 404, statusMessage: 'Machine not found.' })
  }
  const result = machineId
    ? await evaluateInfraAlertOnBackend(alert, organizationId, machineId, async (request) => {
        const raised = await raiseMachineTicket(request, event)
        if (raised.ticketNumber) return { ticketId: raised.ticketId, ticketNumber: raised.ticketNumber }
        // A backend that predates TicketNumber in the response: read the ticket back as the caller.
        const ticket = mapBackendTicketToStore(await backendFetch(event, `tickets/${raised.ticketId}`))
        upsertTicketInStore(ticket, organizationId)
        return { ticketId: raised.ticketId, ticketNumber: ticket.ticketNumber }
      })
    // Filed in the reporting caller's organisation; unassigned (platform administrators only) without one.
    : evaluateInfraAlert(alert, organizationId)

  return {
    success: true,
    alert: {
      type: alert.alertType,
      machine: alert.machineIdentifier,
      severity: alert.severity
    },
    ticket: { ...result, storedIn: machineId ? 'backend' : 'bff' }
  }
})
