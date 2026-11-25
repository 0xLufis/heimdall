import { defineEventHandler, getMethod, readBody, getQuery, createError } from 'h3'
import {
  BUILTIN_METRICS,
  getAllTelemetryMetrics,
  findTelemetryMetricByKey,
  loadUserMetrics,
  saveUserMetrics,
  type TelemetryMetricDefinition
} from '../../utils/telemetryMetrics'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  const method = getMethod(event)

  // GET: Fetch all metrics (built-in + user-defined)
  if (method === 'GET') {
    const query = getQuery(event)
    const key = query.key as string | undefined

    if (key) {
      const found = await findTelemetryMetricByKey(event, key)
      if (!found) {
        throw createError({ statusCode: 404, statusMessage: `Telemetry metric "${key}" not found.` })
      }
      return found
    }

    return await getAllTelemetryMetrics(event)
  }

  // POST: Create or update a user-defined metric
  if (method === 'POST') {
    // The metric catalogue is shared configuration: EndpointConfigManagement, like agent telemetry config.
    await requirePolicy(event, 'EndpointConfigManagement')
    const body = await readBody(event)

    if (!body || !body.key || !body.name || !body.unit) {
      throw createError({
        statusCode: 400,
        statusMessage: 'Metric "key", "name", and "unit" are required to define a telemetry metric.'
      })
    }

    const sanitizedKey = String(body.key)
      .trim()
      .toLowerCase()
      .replace(/[^a-z0-9_]/g, '_')

    const newMetric: TelemetryMetricDefinition = {
      id: body.id || `custom-met-${Date.now()}`,
      key: sanitizedKey,
      name: String(body.name).trim(),
      description: body.description ? String(body.description).trim() : undefined,
      unit: String(body.unit).trim(),
      category: body.category || 'custom',
      sourceType: body.sourceType || 'SystemCim',
      pathOrSymbol: body.pathOrSymbol || undefined,
      nominalValue: Number(body.nominalValue ?? 50.0),
      upperTolerance: Number(body.upperTolerance ?? 80.0),
      lowerTolerance: Number(body.lowerTolerance ?? 20.0),
      isUserDefined: true,
      createdAt: new Date().toISOString()
    }

    if (BUILTIN_METRICS.some(m => m.key === sanitizedKey)) {
      throw createError({ statusCode: 409, statusMessage: `"${sanitizedKey}" is a built-in metric.` })
    }
    // Read, change, replace: the organisation's list in the backend (a refusal or failure is thrown).
    const current = await loadUserMetrics(event)
    const existing = current.find(m => m.key === sanitizedKey)
    const saved: TelemetryMetricDefinition = existing
      ? { ...newMetric, id: existing.id, createdAt: existing.createdAt, updatedAt: new Date().toISOString() }
      : newMetric
    await saveUserMetrics(event, [...current.filter(m => m.key !== sanitizedKey), saved])
    return {
      success: true,
      metric: saved
    }
  }

  // DELETE: Delete a user-defined metric
  if (method === 'DELETE') {
    await requirePolicy(event, 'EndpointConfigManagement')
    const query = getQuery(event)
    const key = query.key as string

    if (!key) {
      throw createError({ statusCode: 400, statusMessage: 'Parameter "key" is required.' })
    }

    if (BUILTIN_METRICS.some(m => m.key === key)) {
      throw createError({
        statusCode: 403,
        statusMessage: 'Cannot delete system built-in telemetry metric.'
      })
    }

    const current = await loadUserMetrics(event)
    if (!current.some(m => m.key === key)) {
      throw createError({ statusCode: 404, statusMessage: `Telemetry metric "${key}" not found.` })
    }
    await saveUserMetrics(event, current.filter(m => m.key !== key))
    return { success: true }
  }

  throw createError({ statusCode: 405, statusMessage: 'Method not allowed' })
})
