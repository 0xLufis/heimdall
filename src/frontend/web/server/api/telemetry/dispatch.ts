import { defineEventHandler, readBody, createError } from 'h3'
import { backendAuthHeaders } from '../../utils/backendProxy'
import { backendBaseUrl } from '../../utils/backendBaseUrl'
import { asFetchError } from '../../../app/utils/fetchError'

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

  try {
    const res: unknown = await $fetch(`${backendBaseUrl()}/api/v1/AgentCommand/${encodeURIComponent(clientPcId)}/update-config` as string, {
      method: 'POST',
      headers: await backendAuthHeaders(event),
      body: { config: body?.config || {} }
    })
    return { success: true, res }
  } catch (caught) {
    const err = asFetchError(caught)
    const statusCode = err?.response?.status ?? err?.statusCode ?? 502
    throw createError({
      statusCode,
      statusMessage: err?.data?.message || err?.data?.Message || 'Failed to dispatch the agent config command'
    })
  }
})
