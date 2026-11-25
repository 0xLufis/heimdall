import { defineEventHandler, readBody, createError } from 'h3'
import { backendFetch } from '../../utils/backendFetch'

/**
 * Queues an UPDATE_CONFIG agent command (`POST /api/v1/AgentCommand/{clientPcId}/update-config`,
 * EndpointConfigManagement) as the caller. The backend signs the command itself; a client-supplied
 * signature is neither needed nor accepted. Backend refusals keep their status, so the UI can tell
 * "signing key not configured" (503) from "not allowed" (403).
 */
export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => ({}))
  const clientPcId = typeof body?.clientPcId === 'string' ? body.clientPcId.trim() : ''
  if (!clientPcId) {
    throw createError({ statusCode: 400, statusMessage: 'clientPcId is required' })
  }

  // Failures map as every backend call's (backendError): a refusal (403) and the backend's 503 ("signing key not
  // configured") keep their status, so the UI tells them apart.
  const res = await backendFetch<unknown>(event, `AgentCommand/${encodeURIComponent(clientPcId)}/update-config`, {
    method: 'POST',
    body: { config: body?.config || {} },
    rejectedMessage: 'Failed to dispatch the agent config command'
  })
  return { success: true, res }
})
