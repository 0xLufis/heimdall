import { defineEventHandler, readBody, createError } from 'h3'
import {
  editTicketWithHistoryInStore,
  editableTicketFields,
  isGuid,
  toBackendTicketPayload
} from '../../utils/ticketsStore'
import { escalationHandoverStateNumber } from '../../../app/utils/backendTicketFields'
import { backendBaseUrl } from '../../utils/backendBaseUrl'
import { requireTicketForCaller, ticketCallerFor } from '../../utils/ticketAccess'
import { contextSessionUser } from '../../utils/authHelper'

export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = (await readBody(event)) || {}
  const sessionUser = contextSessionUser(event)
  const editorName = body.editorName || sessionUser?.name || 'Administrator'
  const reason = body.changeReason || body.reason || 'Field update / correction'

  // Read as the caller (backend tenant filter); 404 when unknown or not theirs, never a placeholder.
  // The sync below runs after the response with the same session headers.
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)
  const ticketId = ticket.id

  // Identity, tenancy and the BFF-kept collections are never taken from the body.
  const updates = editableTicketFields(body)
  const updatedTicket = editTicketWithHistoryInStore(caller.scope, ticketId, updates, editorName, reason) ?? ticket
  const authHeaders = caller.headers

  const syncFailed = (step: string) => (err: any) => {
    console.warn(`[tickets] backend sync of ${ticketId} (${step}) failed: ${err?.statusCode || err?.status || ''} ${err?.message || err}`)
  }

  const syncBackend = async (baseUrl: string) => {
    const path = `${baseUrl}/api/v1/tickets/${encodeURIComponent(ticketId)}`
    if (body.isEscalated === true) {
      await $fetch(`${path}/escalate`, {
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
      await $fetch(`${path}/deescalate`, {
        method: 'POST',
        headers: authHeaders,
        body: {
          resolvedBy: updatedTicket.escalatedBy || editorName,
          resolutionNotes: 'De-escalated via web interface'
        }
      }).catch(syncFailed('de-escalate'))
    }

    if (body.status) {
      await $fetch(`${path}/status`, {
        method: 'PATCH',
        body: JSON.stringify(body.status),
        headers: { ...authHeaders, 'Content-Type': 'application/json' }
      }).catch(syncFailed('status'))
    }

    await $fetch(path, {
      method: 'PUT',
      headers: authHeaders,
      // The backend entity's shape: numeric enums, GUID references only (see toBackendTicketPayload).
      body: toBackendTicketPayload(updatedTicket)
    }).catch(syncFailed('update'))
  }

  // BFF-only tickets have nothing to sync; backend tickets sync in the background.
  if (isGuid(ticketId)) syncBackend(backendBaseUrl()).catch(syncFailed('sync'))

  return {
    success: true,
    ticket: updatedTicket
  }
})
