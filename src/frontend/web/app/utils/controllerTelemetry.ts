import { toRaw } from 'vue'
import type { IndustrialController } from '~/types/domain'

/**
 * The hub's `TelemetryReceived(hostname, mac, TelemetryBroadcastDto)`, sent with every agent report:
 * `{ hostname, macAddress, machineIdentifier, lastOnline, freeDiskSpace, resourceAverages, componentsCount }`.
 * `InventoryUpdated` no longer fires per report, so last seen, disk and CPU / RAM come from here.
 */
export interface TelemetryBroadcast {
  hostname?: string
  macAddress?: string
  machineIdentifier?: string | null
  lastOnline?: string | null
  freeDiskSpace?: unknown
  resourceAverages?: { cpuUsageAverage?: number; ramUsageAverage?: number } | null
}

const norm = (v: unknown) => (typeof v === 'string' ? v.trim().toLowerCase().replace(/-/g, ':') : '')

/** Milliseconds of an ISO time, NaN when there is none. */
const timeOf = (v: unknown): number => (typeof v === 'string' && v ? Date.parse(v) : NaN)

/**
 * Updates the matching controller (MAC address, else machine identifier, else hostname) in place.
 * False when none matches (the caller may reload the list).
 */
export function applyTelemetryBroadcast(controllers: IndustrialController[], hostname: string | undefined, mac: string | undefined, summary: TelemetryBroadcast | null | undefined): boolean {
  const s = summary ?? {}
  const macKey = norm(mac || s.macAddress)
  const idKey = norm(s.machineIdentifier)
  const hostKey = norm(hostname || s.hostname)
  const target = controllers.find(c => macKey && norm(c.macAddress) === macKey)
    ?? controllers.find(c => idKey && norm((c as any).machineIdentifier) === idKey)
    ?? controllers.find(c => hostKey && norm(c.hostname) === hostKey)
  if (!target) return false

  // A report older than the one on screen (e.g. replayed from the agent's spool) does not move last seen,
  // CPU / RAM or disk back.
  const reportedAt = timeOf(s.lastOnline)
  const shownAt = timeOf(target.lastOnline)
  if (Number.isFinite(reportedAt) && Number.isFinite(shownAt) && reportedAt < shownAt) return true

  const seen = s.lastOnline || new Date().toISOString()
  ;(target as any).lastOnline = seen
  ;(target as any).lastSeen = seen
  const telemetry = { ...((target as any).telemetry || {}) }
  if (typeof s.resourceAverages?.cpuUsageAverage === 'number') telemetry.cpuUsagePercent = s.resourceAverages.cpuUsageAverage
  if (typeof s.resourceAverages?.ramUsageAverage === 'number') telemetry.ramUsagePercent = s.resourceAverages.ramUsageAverage
  if (s.freeDiskSpace !== undefined && s.freeDiskSpace !== null) {
    telemetry.diskSpace = s.freeDiskSpace
    // The client PC page reads the disks from here: as fresh as last seen.
    target.freeDiskSpace = s.freeDiskSpace as IndustrialController['freeDiskSpace']
  }
  telemetry.isOnline = true
  ;(target as any).telemetry = telemetry
  return true
}

/** The values of one agent report on a controller: they belong to its `lastOnline`. */
const LIVE_TELEMETRY_FIELDS = ['cpuUsagePercent', 'ramUsagePercent', 'diskSpace', 'isOnline'] as const

/**
 * The fleet poll's copy of a controller, merged with the one on screen: when the screen shows a newer report than
 * the poll (a `TelemetryReceived` broadcast applied it; `GET ClientPc` is served from a cache up to 2 minutes old),
 * its last seen and the values of that report (CPU / RAM averages, free disk, online) stay, so the poll never moves
 * them back. Everything else, and every field the screen has no value for, comes from the poll.
 */
export function keepNewerLiveFields(onScreen: IndustrialController | null | undefined, polled: IndustrialController): IndustrialController {
  if (!onScreen) return polled
  const shown = toRaw(onScreen) as IndustrialController
  const shownAt = timeOf(shown.lastOnline)
  if (!Number.isFinite(shownAt)) return polled
  const polledAt = timeOf(polled.lastOnline)
  if (Number.isFinite(polledAt) && polledAt >= shownAt) return polled

  const telemetry = { isOnline: false, ...polled.telemetry }
  for (const key of LIVE_TELEMETRY_FIELDS) {
    const value = shown.telemetry?.[key]
    if (value !== undefined) (telemetry as Record<string, unknown>)[key] = value
  }
  return {
    ...polled,
    lastOnline: shown.lastOnline,
    lastSeen: shown.lastSeen ?? shown.lastOnline,
    freeDiskSpace: shown.freeDiskSpace !== undefined ? shown.freeDiskSpace : polled.freeDiskSpace,
    telemetry
  }
}
