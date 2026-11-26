import type { H3Event } from 'h3'
import { defineEventHandler, getHeader, getMethod, readBody, getQuery, createError, setResponseHeader } from 'h3'
import {
  BUILTIN_METRICS,
  findTelemetryMetricByKey,
  loadUserMetricsVersion,
  saveUserMetrics,
  type TelemetryMetricDefinition
} from '../../utils/telemetryMetrics'
import { requirePolicy } from '../../utils/authz'

/** `ErrorCode.ConcurrencyConflict`, as the backend answers it. */
const CONCURRENCY_CONFLICT = 2011
const LIST_CHANGED = 'The metric list was changed by someone else since it was read; reload it and apply the change again.'

/**
 * The organisation's list for a change, with optimistic concurrency end to end (review r8 L3 follow-up): the browser
 * sends `If-Match` with the `ETag` of the list it shows (from this route's GET); when the stored list is another
 * version the change is refused with 412 `ConcurrencyConflict` instead of being applied to a list the user has not
 * seen. The change is then saved with `If-Match` of the version read here, so a save between this read and the
 * write is refused by the backend (412, relayed) rather than overwritten.
 */
async function listForChange(event: H3Event) {
  const version = await loadUserMetricsVersion(event)
  const expected = getHeader(event, 'if-match')?.trim()
  if (expected && expected !== '*' && version.etag && !expected.split(',').map(t => t.trim()).includes(version.etag)) {
    throw createError({
      statusCode: 412,
      statusMessage: LIST_CHANGED,
      data: { code: CONCURRENCY_CONFLICT, codeName: 'ConcurrencyConflict', message: LIST_CHANGED }
    })
  }
  return version
}

/** Hands the saved list's version to the browser for its next change. */
function exposeVersion(event: H3Event, etag: string | null) {
  if (etag) setResponseHeader(event, 'ETag', etag)
}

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

    const { metrics, etag } = await loadUserMetricsVersion(event)
    exposeVersion(event, etag)
    return [...BUILTIN_METRICS, ...metrics]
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
    // Read, change, replace: the organisation's list in the backend (a refusal, failure or conflict is thrown).
    const { metrics: current, etag } = await listForChange(event)
    const existing = current.find(m => m.key === sanitizedKey)
    const saved: TelemetryMetricDefinition = existing
      ? { ...newMetric, id: existing.id, createdAt: existing.createdAt, updatedAt: new Date().toISOString() }
      : newMetric
    exposeVersion(event, await saveUserMetrics(event, [...current.filter(m => m.key !== sanitizedKey), saved], etag))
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

    const { metrics: current, etag } = await listForChange(event)
    if (!current.some(m => m.key === key)) {
      throw createError({ statusCode: 404, statusMessage: `Telemetry metric "${key}" not found.` })
    }
    exposeVersion(event, await saveUserMetrics(event, current.filter(m => m.key !== key), etag))
    return { success: true }
  }

  throw createError({ statusCode: 405, statusMessage: 'Method not allowed' })
})
