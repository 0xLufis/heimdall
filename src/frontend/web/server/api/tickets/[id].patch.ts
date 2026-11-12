import { defineEventHandler, readBody, createError } from 'h3'
import {
  editTicketWithHistoryInStore,
  updateTicketInStore,
  findTicketById,
  fetchAndCacheBackendTicket,
  escalationHandoverStateNumber,
  isGuid as isGuidValue,
  toBackendTicketPayload
} from '../../utils/ticketsStore'
import { backendAuthHeaders } from '../../utils/backendProxy'

export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = (await readBody(event)) || {}
  const sessionUser = (event.context as any)?.auth?.user
  const editorName = body.editorName || sessionUser?.name || 'Administrator'
  const reason = body.changeReason || body.reason || 'Field update / correction'

  // Backend calls run as the caller. The sync below runs after the response: without the session the
  // backend answers 401 outside development and the change never reaches it.
  const authHeaders = await backendAuthHeaders(event)
  let ticket = findTicketById(id)
  if (!ticket) {
    ticket = await fetchAndCacheBackendTicket(id, authHeaders)
  }
  if (!ticket) {
    // Unknown here and in the backend: 404, never a placeholder ticket.
    throw createError({ statusCode: 404, statusMessage: `Ticket with ID '${id}' not found` })
  }

  const updatedTicket = editTicketWithHistoryInStore(id, body, editorName, reason) || updateTicketInStore(id, body) || ticket

  const backendBase = process.env.BACKEND_API_URL || 'http://localhost:5099'
  const isGuid = isGuidValue(id)
  const syncFailed = (step: string) => (err: any) => {
    console.warn(`[tickets] backend sync of ${id} (${step}) failed: ${err?.statusCode || err?.status || ''} ${err?.message || err}`)
  }

  const syncBackend = async (baseUrl: string) => {
    if (body.isEscalated === true) {
      await $fetch(`${baseUrl}/api/v1/tickets/${id}/escalate`, {
        method: 'POST',
        headers: authHeaders,
        body: {
          reason: updatedTicket.escalationReason || 'Incident Escalation',
          escalatedBy: updatedTicket.escalatedBy || editorName,
          handoverState: escalationHandoverStateNumber(updatedTicket.escalationHandoverState, 1),
          target: updatedTicket.escalationTarget || 'DedicatedEngineer'
        }
      }).catch(syncFailed('escalate'))
    } else if (body.isEscalated === false) {
      await $fetch(`${baseUrl}/api/v1/tickets/${id}/deescalate`, {
        method: 'POST',
        headers: authHeaders,
        body: {
          resolvedBy: updatedTicket.escalatedBy || editorName,
          resolutionNotes: 'De-escalated via web interface'
        }
      }).catch(syncFailed('de-escalate'))
    }

    if (body.status) {
      await $fetch(`${baseUrl}/api/v1/tickets/${id}/status`, {
        method: 'PATCH',
        body: JSON.stringify(body.status),
        headers: { ...authHeaders, 'Content-Type': 'application/json' }
      }).catch(syncFailed('status'))
    }

    if (isGuid) {
      await $fetch(`${baseUrl}/api/v1/tickets/${id}`, {
        method: 'PUT',
        headers: authHeaders,
        // The backend entity's shape: numeric enums, GUID references only (see toBackendTicketPayload).
        body: toBackendTicketPayload(updatedTicket)
      }).catch(syncFailed('update'))
    }
  }

  // Fire and sync in background
  syncBackend(backendBase).catch(() => {
    if (backendBase.includes('5099')) {
      syncBackend('http://localhost:5001').catch(() => {})
    }
  })

  return {
    success: true,
    ticket: updatedTicket
  }
})
