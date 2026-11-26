import { defineEventHandler, readBody, createError, type H3Event } from 'h3'
import {
  editTicketWithHistoryInStore,
  editableTicketFields,
  toBackendTicketPayload,
  type MaintenanceTicket
} from '../../utils/ticketsStore'
import { escalationHandoverStateNumber } from '../../../app/utils/backendTicketFields'
import { backendRequest } from '../../utils/backendFetch'
import { requireTicketForCaller, ticketCallerFor } from '../../utils/ticketAccess'
import { contextSessionUser } from '../../utils/authHelper'
import { recordStatusTransition } from '../../utils/ticketCommentsBackend'

/**
 * Edits a ticket. A backend ticket is written to the backend first, as the caller (escalation,
 * status, then the entity); the BFF cache takes the edit only once the backend accepted it. A
 * backend 4xx (400: an unknown or foreign machine / client PC / component, 403, 404) is answered
 * with its status and message, anything else with 502, and the cache keeps the stored ticket: never
 * a local copy the backend does not have.
 */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = (await readBody(event)) || {}
  const sessionUser = contextSessionUser(event)
  const editorName = body.editorName || sessionUser?.name || sessionUser?.email || sessionUser?.id || 'unknown'
  const reason = body.changeReason || body.reason || 'Field update / correction'

  // Read as the caller (backend tenant filter); 404 when unknown or not theirs, never a placeholder.
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)
  const ticketId = ticket.id

  // Identity, tenancy and the BFF-kept collections are never taken from the body.
  const updates = editableTicketFields(body)

  await writeToBackend(event, caller.headers, ticketId, { ...ticket, ...updates } as MaintenanceTicket, body, editorName)
  // The comment note the web app posts for this change is accepted only when it matches (comments.post, r10 D-4).
  if (typeof body.status === 'string' && body.status !== ticket.status && sessionUser?.id) {
    recordStatusTransition(ticketId, sessionUser.id, String(ticket.status), body.status)
  }

  const updatedTicket = editTicketWithHistoryInStore(caller.scope, ticketId, updates, editorName, reason) ?? ticket
  return {
    success: true,
    ticket: updatedTicket
  }
})

/** Escalation, status and entity update of a backend ticket, in that order; the first refusal is thrown. */
async function writeToBackend(
  event: H3Event,
  headers: Record<string, string>,
  ticketId: string,
  proposed: MaintenanceTicket,
  body: Record<string, any>,
  editorName: string
): Promise<void> {
  const path = `tickets/${encodeURIComponent(ticketId)}`
  // Every step fails as any backend call does (backendError); the first refusal stops the edit.
  const send = (url: string, options: { method: 'POST' | 'PATCH' | 'PUT'; headers: Record<string, string>; body: unknown }): Promise<unknown> =>
    backendRequest(event, url, options.headers, {
      method: options.method,
      body: options.body,
      rejectedMessage: 'The backend rejected the ticket change.',
      unavailableMessage: 'The Heimdall backend is unavailable; the ticket was not changed.'
    })
  const step = async (_name: string, run: () => Promise<unknown>) => {
    await run()
  }

  if (body.isEscalated === true) {
    await step('escalate', () => send(`${path}/escalate`, {
      method: 'POST',
      headers,
      body: {
        reason: proposed.escalationReason || 'Incident Escalation',
        escalatedBy: proposed.escalatedBy || editorName,
        handoverState: escalationHandoverStateNumber(proposed.escalationHandoverState, 1),
        target: proposed.escalationTarget || 'DedicatedEngineer'
      }
    }))
  } else if (body.isEscalated === false) {
    await step('de-escalate', () => send(`${path}/deescalate`, {
      method: 'POST',
      headers,
      body: {
        resolvedBy: proposed.escalatedBy || editorName,
        resolutionNotes: 'De-escalated via web interface'
      }
    }))
  }

  if (body.status) {
    await step('status', () => send(`${path}/status`, {
      method: 'PATCH',
      body: JSON.stringify(body.status),
      headers: { ...headers, 'Content-Type': 'application/json' }
    }))
  }

  // The backend entity's shape: numeric enums, GUID references only (see toBackendTicketPayload).
  await step('update', () => send(path, { method: 'PUT', headers, body: toBackendTicketPayload(proposed) }))
}
