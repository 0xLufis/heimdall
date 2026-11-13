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

  const seen = s.lastOnline || new Date().toISOString()
  ;(target as any).lastOnline = seen
  ;(target as any).lastSeen = seen
  const telemetry = { ...((target as any).telemetry || {}) }
  if (typeof s.resourceAverages?.cpuUsageAverage === 'number') telemetry.cpuUsagePercent = s.resourceAverages.cpuUsageAverage
  if (typeof s.resourceAverages?.ramUsageAverage === 'number') telemetry.ramUsagePercent = s.resourceAverages.ramUsageAverage
  if (s.freeDiskSpace !== undefined && s.freeDiskSpace !== null) telemetry.diskSpace = s.freeDiskSpace
  telemetry.isOnline = true
  ;(target as any).telemetry = telemetry
  return true
}
