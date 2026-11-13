import { createError } from 'h3'
import { bffServiceKeyHeaders } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'
import { machinesStore } from './machinesStore'
import { isGuid } from './ticketsStore'
import { asFetchError } from '../../app/utils/fetchError'

/** Body of the backend's `POST /api/v1/tickets/machine-raised` (`MachineRaisedTicketRequestDto`). */
export interface MachineRaisedTicketRequest {
  machineId: string
  alarmCode: string
  title: string
  description?: string
  priority: 'Critical' | 'High' | 'Medium' | 'Low'
  isLineStop: boolean
  controllerSource?: string
  targetComponentId?: string
  targetComponentDeviceTag?: string
}

/** The backend's `MachineRaisedTicketResponseDto`. */
export interface MachineRaisedTicketResponse {
  ticketId: string
  /** `TKT-000042`, allocated when the backend saved the ticket; null only from a backend that predates it. */
  ticketNumber: string | null
  ticketTitle: string
  status: string
  assignedTo?: string | null
  assignedGroupName?: string | null
  isEscalated?: boolean
  delegationRecipeName?: string | null
  createdAt: string
}

/**
 * Raises a machine ticket in the backend. The endpoint has no user session: it takes the edge
 * agent key or the BFF service key (`X-Heimdall-Service-Key`, `HEIMDALL_BFF_SERVICE_KEY`), so every
 * BFF caller goes through here. Callers check first that the session may see the machine; the
 * backend files the ticket in the machine's organisation. Backend 4xx keeps its status, anything
 * else is 502: never a silent local ticket.
 */
export async function raiseMachineTicket(request: MachineRaisedTicketRequest): Promise<MachineRaisedTicketResponse> {
  let res: any
  try {
    res = await $fetch<any>(`${backendBaseUrl()}/api/v1/tickets/machine-raised`, {
      method: 'POST',
      headers: bffServiceKeyHeaders(),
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
  return {
    ticketId: String(ticketId),
    ticketNumber: (res.ticketNumber ?? res.TicketNumber) ? String(res.ticketNumber ?? res.TicketNumber) : null,
    ticketTitle: String(res.ticketTitle ?? res.TicketTitle ?? ''),
    status: String(res.status ?? res.Status ?? 'Open'),
    assignedTo: res.assignedTo ?? res.AssignedTo ?? null,
    assignedGroupName: res.assignedGroupName ?? res.AssignedGroupName ?? null,
    isEscalated: Boolean(res.isEscalated ?? res.IsEscalated),
    delegationRecipeName: res.delegationRecipeName ?? res.DelegationRecipeName ?? null,
    createdAt: String(res.createdAt ?? res.CreatedAt ?? new Date().toISOString())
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
