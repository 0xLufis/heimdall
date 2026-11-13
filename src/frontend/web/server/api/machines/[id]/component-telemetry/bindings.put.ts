import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { backendFetch } from '../../../../utils/backendFetch'
import { isGuid } from '../../../../utils/ticketsStore'
import { normalizeComponentTelemetryBindings } from '../../../../../app/utils/componentTelemetry'

/** Replaces every binding of the station (`{ bindings: [{ componentId, metric, label?, unit? }] }`; EndpointConfigManagement). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'EndpointConfigManagement')
  const id = event.context.params?.id
  if (!isGuid(id)) throw createError({ statusCode: 404, statusMessage: 'Station not found.' })
  const body = await readBody(event).catch(() => null)
  if (!body || !Array.isArray(body.bindings)) throw createError({ statusCode: 400, statusMessage: 'bindings[] is required.' })
  const check = normalizeComponentTelemetryBindings(body.bindings)
  if (!check.ok) throw createError({ statusCode: 400, statusMessage: check.error })
  return backendFetch(event, `machine/${id}/component-telemetry/bindings`, { method: 'PUT', body: { bindings: check.bindings } })
})
