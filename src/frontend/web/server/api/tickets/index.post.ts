import { defineEventHandler, readBody, createError } from 'h3'
import { upsertTicketInStore, mapBackendTicketToStore, toBackendTicketPayload, type MaintenanceTicket, type TicketStatus } from '../../utils/ticketsStore'
import { backendBaseUrl } from '../../utils/backendBaseUrl'
import { fallbackOrganizationOf, ticketCallerFor } from '../../utils/ticketAccess'
import { asFetchError, backendErrorMessage } from '../../../app/utils/fetchError'
import { resolveSessionUser } from '../../utils/authHelper'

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

  // The reporter is the signed-in caller: the backend sets createdBy from the authenticated caller and
  // ignores a body value, so reportedBy* in the body are not used either. Neither is organizationId:
  // a tenant caller's ticket belongs to its organisation (the backend decides; the cache follows it).
  const sessionUser = await resolveSessionUser(event)
  if (!sessionUser?.id) {
    throw createError({ statusCode: 401, statusMessage: 'Unauthorized: Authentication required' })
  }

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
    status: (body.status || 'Open') as TicketStatus,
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
    reportedByUserId: sessionUser.id,
    reportedByUserName: sessionUser.name || sessionUser.email || sessionUser.id,
    assignedTechnicianId: body.assignedTechnicianId,
    assignedTechnicianName: body.assignedTechnicianName,
    // Files are uploaded to the backend afterwards (POST /api/tickets/{id}/attachments); a create
    // body's inline attachments (data URLs) are not kept in the BFF.
    attachments: []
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
  } catch (caught) {
    const err = asFetchError(caught)
    const status = Number(err?.statusCode || err?.status || err?.response?.status) || 0
    console.warn(`[tickets] backend create failed: ${status || ''} ${err?.message || caught}`)
    // Pass the backend's client errors through with its message (400: unknown assignee, or a machine /
    // client PC / equipment / component that is unknown or another organisation's; 401/403 policy);
    // anything else is 502. Nothing is cached either way: there is no local copy of a refused ticket.
    if (status >= 400 && status < 500) {
      throw createError({ statusCode: status, statusMessage: backendErrorMessage(err?.data, err?.statusMessage || 'The backend rejected the ticket.'), data: err?.data })
    }
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is unavailable; the ticket was not created.' })
  }
  if (!created || !(created.id || created.Id)) {
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend did not return the created ticket.' })
  }

  const fromBackend = mapBackendTicketToStore(created)
  // Backend fields win; the BFF keeps what the backend entity has no column for (station names and
  // custom identifiers, category, error code, SFC, attachments, the reporter's user id). The SLA due
  // date is the backend's (TicketSlaPolicy by priority), never computed here.
  const newTicket = {
    ...fromBackend,
    // The backend's per-organisation number only; a client-sent number is ignored.
    ticketNumber: fromBackend.ticketNumber,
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
    // The backend's reporter (the caller's name); the session user's id, which the backend does not keep.
    reportedByUserId: sessionUser.id,
    reportedByUserName: fromBackend.reportedByUserName || requested.reportedByUserName!,
    assignedTechnicianId: requested.assignedTechnicianId || fromBackend.assignedTechnicianId,
    assignedTechnicianName: requested.assignedTechnicianName || fromBackend.assignedTechnicianName,
    attachments: [],
    comments: [],
    changeHistory: []
  } as MaintenanceTicket

  // The backend names the ticket's organisation; the caller's when it does not.
  upsertTicketInStore(newTicket, fallbackOrganizationOf(caller))

  return {
    success: true,
    ticket: newTicket
  }
})
