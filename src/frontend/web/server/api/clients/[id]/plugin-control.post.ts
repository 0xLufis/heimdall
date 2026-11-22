import { defineEventHandler, getRouterParam, readBody, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'
import { validatePluginControlBody } from '../../../../app/utils/pluginControlRequest'

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

export interface PluginControlResponse {
  message?: string
}

/**
 * Queues a signed `PLUGIN_CONTROL` command for one plugin on one client PC
 * (`POST /api/v1/AgentCommand/{clientPcId}/plugin-control`) as the caller: `{ pluginId, operation, enabled?,
 * configuration?, actionName?, arguments? }`, operation `start` | `stop` | `restart` | `rollback` | `configure` |
 * `action`. Needs EndpointConfigManagement, like the backend endpoint. Only the documented fields of the chosen
 * operation are forwarded; the backend's refusals (403 for a client PC without an organisation, 404, 409 without a
 * machine identifier, 503 without a signing key) keep their status and text. Configuration values are never logged
 * or answered back.
 */
export default defineEventHandler(async (event): Promise<PluginControlResponse> => {
  await requirePolicy(event, 'EndpointConfigManagement')
  const id = getRouterParam(event, 'id')?.trim() ?? ''
  if (!GUID.test(id)) throw createError({ statusCode: 400, statusMessage: 'Client PC id must be a GUID.' })
  const raw = await readBody(event).catch(() => null)
  const checked = validatePluginControlBody(raw)
  if ('error' in checked) throw createError({ statusCode: 400, statusMessage: checked.error })
  const answer = await backendFetch<{ message?: string; Message?: string }>(event, `AgentCommand/${encodeURIComponent(id)}/plugin-control`, {
    method: 'POST',
    body: checked.body
  })
  return { message: answer?.message ?? answer?.Message ?? 'Command queued successfully' }
})
