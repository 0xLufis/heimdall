import type { H3Event } from 'h3'
import { createError } from 'h3'
import { bffServiceKeyHeaders } from './backendProxy'
import { forwardedForHeaders } from './forwardedFor'
import { backendBaseUrl } from './backendBaseUrl'
import { machinesStore } from './machinesStore'
import { isGuid } from './ticketsStore'
import { asFetchError } from '../../app/utils/fetchError'

/** Body of the backend's `POST /api/v1/tickets/machine-raised` (`MachineRaisedTicketRequestDto`). */
export interface MachineRaisedTicketRequest {
  machineId: string
  /** Legacy free-form code (a number is read as the error number); may be empty when errorNumber / errorName is given. */
  alarmCode: string
  /** Optional numeric error code, symbolic name, catalog revision and definition version (backend resolves the definition). */
  errorNumber?: number
  errorName?: string
  catalogVersion?: number
  errorVersion?: number
  title: string
  description?: string
  priority: 'Critical' | 'High' | 'Medium' | 'Low'
  isLineStop: boolean
  controllerSource?: string
  targetComponentId?: string
  targetComponentDeviceTag?: string
}

/**
 * The backend's `MachineRaisedTicketReceiptDto`: the ticket's id and number only. Assignee, group and
 * delegation recipe are not echoed (the endpoint skips the user session); a caller that shows more
 * reads the ticket as the session user (`GET /api/v1/tickets/{id}` with `backendAuthHeaders(event)`).
 */
export interface MachineRaisedTicketReceipt {
  ticketId: string
  /** `TKT-000042`, allocated when the backend saved the ticket; null only from a backend that predates it. */
  ticketNumber: string | null
  /** How the backend resolved the error code (CatalogRevision, Current, History, Unresolved); null from an older backend. */
  errorResolution: string | null
  errorDefinitionId: string | null
  errorDefinitionVersion: number | null
}

/**
 * Raises a machine ticket in the backend. The endpoint has no user session: it takes the edge
 * agent key or the BFF service key (`X-Heimdall-Service-Key`, `HEIMDALL_BFF_SERVICE_KEY`), so every
 * BFF caller goes through here. Callers check first that the session may see the machine; the
 * backend files the ticket in the machine's organisation. Backend 4xx keeps its status, anything
 * else is 502: never a silent local ticket. `event` is the request the ticket is raised for: its
 * socket address goes along as `X-Forwarded-For`.
 */
export async function raiseMachineTicket(request: MachineRaisedTicketRequest, event?: H3Event | null): Promise<MachineRaisedTicketReceipt> {
  let res: any
  try {
    res = await $fetch<any>(`${backendBaseUrl()}/api/v1/tickets/machine-raised`, {
      method: 'POST',
      headers: { ...forwardedForHeaders(event), ...bffServiceKeyHeaders() },
      body: request,
      timeout: 10000
    })
  } catch (caught) {
    const err = asFetchError(caught)
    const status = Number(err?.response?.status || err?.statusCode || err?.status) || 0
    console.warn(`[machine-raised] backend ticket create failed: ${status || ''} ${err?.message || caught}`)
    if (status >= 400 && status < 500) {
      throw createError({ statusCode: status, statusMessage: err?.data?.error || err?.data?.title || 'The backend rejected the machine ticket.' })
    }
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is unavailable; the ticket was not created.' })
  }
  const ticketId = res?.ticketId ?? res?.TicketId
  if (!ticketId) throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend did not return the raised ticket.' })
  const ticketNumber = res.ticketNumber ?? res.TicketNumber
  return {
    ticketId: String(ticketId),
    ticketNumber: ticketNumber ? String(ticketNumber) : null,
    errorResolution: res.errorResolution ?? null,
    errorDefinitionId: res.errorDefinitionId ?? null,
    errorDefinitionVersion: typeof res.errorDefinitionVersion === 'number' ? res.errorDefinitionVersion : null
  }
}

/** The backend machine (GUID) an alert's identifier or hostname names: directly, or through the fleet cache (id, custom identifier, controller hostname). */
export function backendMachineIdFor(identifier: string, hostname: string): string | null {
  for (const key of [identifier, hostname]) {
    if (isGuid(key)) return key
    const byId = machinesStore.getMachineById(key)
    if (byId && isGuid(byId.id)) return byId.id
  }
  const lowerHost = hostname.toLowerCase()
  const byController = machinesStore.getAllMachines({ status: 'all' })
    .find(m => m.controllers?.some(c => c.hostname?.toLowerCase() === lowerHost))
  return byController && isGuid(byController.id) ? byController.id : null
}
