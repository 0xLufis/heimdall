/**
 * Client PC history as the page reads it: resource metrics per minute or bucket
 * (`GET /api/clients/{id}/metrics`) and the agent command list (`GET /api/clients/{id}/commands`).
 *
 * Metrics: `resolution=auto` answers per-minute points for short windows and buckets (300, 900,
 * 3600, 21600 or 86400 s) for longer ones: the point spacing is read from `resolutionSeconds`, not
 * assumed. Minutes without a report are absent, so the chart draws a gap. A window longer than the
 * retention is cut: the returned `from` says where the history starts.
 *
 * Commands: agents do not acknowledge commands, so the states are `queued`, `delivered` and `failed`
 * (`result: "expired"`: never delivered); a command queued before delivery times were recorded is
 * `delivered` without a time. `createdBy` is null for commands the backend queued itself.
 */
import type { StatusTone } from '~/components/common/StatusBadge.vue'
import { bucketSizeWord } from '~/utils/trendSeries'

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
  resolutionSeconds: number
  points: ClientPcMetricPoint[]
}

export const HISTORY_WINDOWS = [
  { value: '1h', label: '1 h', ms: 3_600_000 },
  { value: '8h', label: '8 h', ms: 8 * 3_600_000 },
  { value: '24h', label: '24 h', ms: 24 * 3_600_000 },
  { value: '7d', label: '7 d', ms: 7 * 24 * 3_600_000 }
] as const

export type HistoryWindow = typeof HISTORY_WINDOWS[number]['value']

export const windowMs = (window: HistoryWindow): number => HISTORY_WINDOWS.find(w => w.value === window)!.ms

/** A resource sample placed in time: a history point or a live report. */
export interface ResourceSample { t: number; cpu: number | null; ram: number | null }

const finite = (v: unknown): v is number => typeof v === 'number' && Number.isFinite(v)

/** History points placed in time, oldest first; rows without a readable time are dropped, missing values stay null. */
export function historySamples(points: readonly ClientPcMetricPoint[] | null | undefined): ResourceSample[] {
  const out: ResourceSample[] = []
  for (const p of points ?? []) {
    const t = Date.parse(p.t)
    if (!Number.isFinite(t)) continue
    out.push({ t, cpu: finite(p.cpuPercent) ? p.cpuPercent : null, ram: finite(p.memoryPercent) ? p.memoryPercent : null })
  }
  return out.sort((a, b) => a.t - b.t)
}

/**
 * The history followed by the live reports that are newer than its last point (and inside the
 * window). Without history the live reports alone are the series: the fallback when the history
 * route is not there.
 */
export function withLiveReports(history: readonly ResourceSample[], live: readonly ResourceSample[], from: number | null = null): ResourceSample[] {
  const last = history.length ? history[history.length - 1]!.t : -Infinity
  const newer = live.filter(s => s.t > last && (from === null || s.t >= from))
  return [...history, ...newer]
}

/** One series of the samples for the chart; samples without that value are left out (the chart shows the gap). */
export function seriesOf(samples: readonly ResourceSample[], key: 'cpu' | 'ram'): Array<{ t: number; value: number }> {
  return samples.filter(s => s[key] !== null).map(s => ({ t: s.t, value: s[key] as number }))
}

/** "per-minute averages" or "5-minute means": what one history point is, from `resolutionSeconds`. */
export function historyPointNoun(resolutionSeconds: number | null | undefined): string {
  const s = resolutionSeconds ?? 60
  return s <= 60 ? 'per-minute averages' : `${bucketSizeWord(s)} means`
}

/**
 * True when the server cut the window: the returned `from` is later than the requested one by more
 * than one point spacing (a window above the retention).
 */
export function windowWasCut(requestedFrom: number, response: Pick<ClientPcMetricsResponse, 'from' | 'resolutionSeconds'>): boolean {
  const returned = Date.parse(response.from)
  return Number.isFinite(returned) && returned - requestedFrom > Math.max(60, response.resolutionSeconds || 60) * 1000
}

// ───────────────────────────────────────────────────────────────── commands

export type AgentCommandStatus = 'queued' | 'delivered' | 'completed' | 'failed'

export interface AgentCommandItem {
  id: string
  type: string
  status: AgentCommandStatus | string
  createdAt: string
  createdBy: string | null
  deliveredAt: string | null
  completedAt: string | null
  result: string | null
  summary: string
}

/** Filters the list offers. No "completed": agents do not acknowledge commands, so nothing ever is. */
export const COMMAND_FILTERS = [
  { value: 'all', label: 'All' },
  { value: 'queued', label: 'Queued' },
  { value: 'delivered', label: 'Delivered' },
  { value: 'failed', label: 'Failed' }
] as const

export type CommandFilter = typeof COMMAND_FILTERS[number]['value']

/** The state of a command in words. `failed` with `result: "expired"` was never delivered. */
export function commandState(command: Pick<AgentCommandItem, 'status' | 'result'>): { label: string; tone: StatusTone } {
  switch (command.status) {
    case 'queued': return { label: 'Queued', tone: 'info' }
    case 'delivered': return { label: 'Delivered', tone: 'ok' }
    case 'completed': return { label: 'Completed', tone: 'ok' }
    case 'failed':
      return command.result === 'expired'
        ? { label: 'Expired, not delivered', tone: 'bad' }
        : { label: command.result ? `Failed: ${command.result}` : 'Failed', tone: 'bad' }
    default: return { label: String(command.status || 'Unknown'), tone: 'neutral' }
  }
}

/** Who queued it: the user's name, or "system" for a command the backend queued itself. */
export const commandActor = (command: Pick<AgentCommandItem, 'createdBy'>): string => command.createdBy || 'system'

/** `UPDATE_CONFIG` -> "Update config". */
export const commandTypeLabel = (type: string): string => {
  const words = String(type || '').replace(/_/g, ' ').toLowerCase()
  return words ? words.charAt(0).toUpperCase() + words.slice(1) : 'Command'
}

/** Queued commands first (they are what the agent still has to pick up), then newest first. */
export function sortCommands<T extends Pick<AgentCommandItem, 'status' | 'createdAt'>>(items: readonly T[]): T[] {
  const rank = (c: T) => (c.status === 'queued' ? 0 : 1)
  return [...items].sort((a, b) => rank(a) - rank(b) || Date.parse(b.createdAt) - Date.parse(a.createdAt))
}
