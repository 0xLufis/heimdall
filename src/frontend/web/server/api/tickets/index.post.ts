import { defineEventHandler, readBody, createError } from 'h3'
import { upsertTicketInStore, mapBackendTicketToStore, toBackendTicketPayload, type MaintenanceTicket } from '../../utils/ticketsStore'
import { ensureBetterAuthProfile } from '../../utils/authProfiles'
import { backendBaseUrl } from '../../utils/backendProxy'
import { fallbackOrganizationOf, ticketCallerFor } from '../../utils/ticketAccess'

export default defineEventHandler(async (event) => {
  const body = await readBody(event)

  if (!body || !body.title || !body.description) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Title and description are required for maintenance tickets.'
    })
  }

  const now = new Date()
  const priority = body.priority || 'Medium'

  // Calculate SLA due timestamp based on user override or priority matrix
  let slaHours = body.slaHours ?? 24
  if (!body.slaHours) {
    if (priority === 'Critical') slaHours = 4
    else if (priority === 'High') slaHours = 8
    else if (priority === 'Medium') slaHours = 24
    else if (priority === 'Low') slaHours = 48
  }

  const slaDueAt = new Date(now.getTime() + slaHours * 3600 * 1000).toISOString()

  const sessionUser = (event.context as any)?.auth?.user
  const reportedByUserId = body.reportedByUserId || sessionUser?.id || 'usr-admin-primary'
  const reportedByUserName = body.reportedByUserName || sessionUser?.name || 'System Administrator'

  // Automatic escalation detection for robot collisions or critical threshold
  const textToScan = `${body.title} ${body.description} ${Array.isArray(body.tags) ? body.tags.join(' ') : ''}`.toLowerCase()
  let isEscalated = Boolean(body.isEscalated ?? false)
  let escalationReason = body.escalationReason || null
  let escalationTarget = body.escalationTarget || null
  let escalationHandoverState = body.escalationHandoverState || null

  if (textToScan.includes('collision') || textToScan.includes('robot collision') || textToScan.includes('crash')) {
    isEscalated = true
    escalationReason = escalationReason || 'Automatic Trigger: Robot collision detected on cell'
    escalationTarget = 'DedicatedEngineer'
    escalationHandoverState = 'HandOff'
  }

  const isLineStop = Boolean(body.isLineStop ?? false)
  const lineStopDurationMinutes = body.lineStopDurationMinutes !== undefined
    ? Number(body.lineStopDurationMinutes)
    : (isLineStop ? 0 : undefined)

  // Everything the caller asked for, in BFF-store terms. No id (the backend assigns the GUID) and
  // no invented telemetry: only a snapshot the caller actually sent is kept.
  const requested: Partial<MaintenanceTicket> = {
    stationId: body.stationId || 'GENERAL-FACTORY',
    stationName: body.stationName || body.stationId || 'General Factory Station',
    machineType: body.machineType,
    groupId: body.groupId,
    controllerId: body.controllerId,
    title: body.title,
    description: body.description,
    status: (body.status || 'Open') as any,
    priority,
    category: body.category || 'Error',
    issueType: body.issueType || 'Maintenance',
    originatorType: body.originatorType || 'ManualUser',
    isLineStop,
    lineStopDurationMinutes,
    responsibleDepartment: body.responsibleDepartment || 'Assy',
    externalOperatorId: body.externalOperatorId || null,
    externalOperatorName: body.externalOperatorName || null,
    startedAt: body.status === 'InProgress' ? now.toISOString() : undefined,
    qrScannedAt: body.qrScannedAt || undefined,
    reactionTimeMinutes: body.reactionTimeMinutes || undefined,
    reservedBy: body.reservedBy || undefined,
    errorGroup: body.errorGroup,
    errorCode: body.errorCode,
    tags: Array.isArray(body.tags) ? body.tags : [],
    sfc: body.sfc,
    pendingReason: body.pendingReason || 'None',
    pendingDetails: body.pendingDetails || null,
    isEscalated,
    escalationReason,
    escalationTarget,
    escalationHandoverState,
    escalatedAt: isEscalated ? (body.escalatedAt || now.toISOString()) : null,
    escalatedBy: isEscalated ? (body.escalatedBy || 'System:AutoCollisionRule') : null,
    telemetrySnapshot: body.telemetrySnapshot || undefined,
    reportedByUserId,
    reportedByUserName,
    assignedTechnicianId: body.assignedTechnicianId,
    assignedTechnicianName: body.assignedTechnicianName,
    slaDueAt,
    attachments: body.attachments || []
  } as Partial<MaintenanceTicket>

  // Create in the backend first, as the caller; the BFF only caches what the backend stored.
  const caller = await ticketCallerFor(event)
  let created: any
  try {
    created = await $fetch<any>(`${backendBaseUrl()}/api/v1/tickets`, {
      method: 'POST',
      headers: caller.headers,
      body: toBackendTicketPayload(requested)
    })
  } catch (err: any) {
    const status = Number(err?.statusCode || err?.status || err?.response?.status) || 0
    console.warn(`[tickets] backend create failed: ${status || ''} ${err?.message || err}`)
    // Pass the backend's client errors through (400 validation, 401/403 policy); anything else is 502.
    if (status >= 400 && status < 500) {
      throw createError({ statusCode: status, statusMessage: err?.data?.title || err?.statusMessage || 'The backend rejected the ticket.' })
    }
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is unavailable; the ticket was not created.' })
  }
  if (!created || !(created.id || created.Id)) {
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend did not return the created ticket.' })
  }

  const fromBackend = mapBackendTicketToStore(created)
  // Backend fields win; the BFF keeps what the backend entity has no column for (station names and
  // custom identifiers, category, error code, SFC, SLA, attachments, the reporter's user id).
  const newTicket = {
    ...fromBackend,
    ticketNumber: body.ticketNumber || fromBackend.ticketNumber,
    stationId: fromBackend.stationId || requested.stationId!,
    stationName: fromBackend.stationName || requested.stationName!,
    machineType: requested.machineType ?? fromBackend.machineType,
    groupId: (requested as any).groupId ?? (fromBackend as any).groupId,
    controllerId: fromBackend.controllerId || requested.controllerId,
    category: requested.category,
    errorGroup: requested.errorGroup,
    errorCode: requested.errorCode,
    sfc: requested.sfc,
    tags: fromBackend.tags?.length ? fromBackend.tags : requested.tags,
    reportedByUserId,
    reportedByUserName,
    assignedTechnicianId: requested.assignedTechnicianId || fromBackend.assignedTechnicianId,
    assignedTechnicianName: requested.assignedTechnicianName || fromBackend.assignedTechnicianName,
    slaDueAt,
    attachments: requested.attachments || [],
    comments: [],
    changeHistory: []
  } as MaintenanceTicket

  // The backend names the ticket's organisation; the caller's when it does not.
  upsertTicketInStore(newTicket, fallbackOrganizationOf(caller))

  // Only once the ticket exists: the reporter and an assigned technician get Better-Auth profiles.
  await ensureBetterAuthProfile(reportedByUserId, { name: reportedByUserName, role: 'operator' })
  if (body.assignedTechnicianId) {
    await ensureBetterAuthProfile(body.assignedTechnicianId, {
      name: body.assignedTechnicianName,
      role: 'technician'
    })
  }

  return {
    success: true,
    ticket: newTicket
  }
})
