import { defineEventHandler, readBody, createError } from 'h3'
import { evaluateInfraAlert, clearDedupWindow, type InfraAlert } from '../../../utils/infraAlertAutoTicketing'
import { UNASSIGNED_ORGANIZATION } from '../../../utils/ticketsStore'
import { ticketScopeFor } from '../../../utils/ticketAccess'
import { requirePolicy } from '../../../utils/authz'

/**
 * Infrastructure-monitor integration: raises (or deduplicates) a BFF ticket for an infrastructure
 * alert. Raising monitor tickets is endpoint configuration (EndpointConfigManagement); clearing the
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

  // Filed in the reporting caller's organisation; unassigned (platform administrators only) without one.
  const result = evaluateInfraAlert(alert, (await ticketScopeFor(event)).organizationId ?? UNASSIGNED_ORGANIZATION)

  return {
    success: true,
    alert: {
      type: alert.alertType,
      machine: alert.machineIdentifier,
      severity: alert.severity
    },
    ticket: result
  }
})
