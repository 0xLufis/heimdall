import { defineEventHandler, readBody, getMethod, createError } from 'h3'
import { backendFetch } from '../../utils/backendFetch'

/**
 * The active organisation's saved telemetry templates (`GET/PUT /api/v1/telemetry/templates`,
 * `TelemetryTemplatesController`: every member reads, EndpointConfigManagement replaces), called as the caller.
 * - GET answers the list (an empty one until some are saved).
 * - PUT / POST replaces the list with the request body and answers `{ success: true, res }` once stored.
 * - Backend refusals (401, 403, 400) and failures are thrown like every backend call (`backendError`).
 */
export default defineEventHandler(async (event) => {
  const method = getMethod(event)
  if (method === 'GET') {
    const res = await backendFetch<unknown>(event, 'telemetry/templates')
    return Array.isArray(res) ? res : []
  }
  if (method === 'PUT' || method === 'POST') {
    const body = await readBody(event)
    const res = await backendFetch<unknown>(event, 'telemetry/templates', {
      method: 'PUT',
      body,
      rejectedMessage: 'Failed to save telemetry templates',
      unavailableMessage: 'Failed to save telemetry templates: the Heimdall backend is unavailable.'
    })
    return { success: true, res }
  }
  throw createError({ statusCode: 405, statusMessage: 'Method Not Allowed' })
})
