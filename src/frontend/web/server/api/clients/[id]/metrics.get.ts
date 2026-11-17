import { defineEventHandler, getRouterParam, getQuery, createError } from 'h3'
import { requireUser } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'

/** One minute or bucket of a client PC's resource history; a value the agent did not report is `null`. */
export interface ClientPcMetricPoint {
  t: string
  cpuPercent: number | null
  memoryPercent: number | null
  diskFreeBytes: number | null
  samples: number
}

export interface ClientPcMetricsResponse {
  controllerId: string
  from: string
  to: string
  /** 60 for per-minute points, larger when the window was bucketed. */
  resolutionSeconds: number
  /** Oldest first; minutes without a report are absent. */
  points: ClientPcMetricPoint[]
  /** Days of reports the backend keeps (`ClientPc:MetricHistoryRetentionDays`); absent from older backends. Passed through. */
  retentionDays?: number | null
}

const single = (value: unknown): string | undefined =>
  typeof value === 'string' && value.trim() !== '' ? value.trim() : undefined

/**
 * A client PC's CPU / memory / free-disk history (`GET /api/v1/ClientPc/{id}/metrics`), as the caller:
 * `from` / `to` (ISO instants, default the last 24 hours) and `resolution` (`auto` | `minute`) are passed
 * through; the backend validates them and applies the caller's organisation scope (404 outside it).
 */
export default defineEventHandler(async (event): Promise<ClientPcMetricsResponse> => {
  await requireUser(event)
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Client PC id is required.' })
  const query = getQuery(event)
  const forwarded: Record<string, string> = {}
  for (const key of ['from', 'to', 'resolution'] as const) {
    const value = single(query[key])
    if (value !== undefined) forwarded[key] = value
  }
  return await backendFetch<ClientPcMetricsResponse>(event, `ClientPc/${encodeURIComponent(id)}/metrics`, { query: forwarded })
})
