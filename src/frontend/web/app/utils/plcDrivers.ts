/**
 * Health of the edge agent's PLC drivers, as the agent reports it (`PlcDriverHealth` records in the
 * industrial-OT component) and the backend stores it in the client PC's `system_metadata.PlcDrivers`.
 * The agent serialises PascalCase; both casings are read.
 */
export interface PlcDriverHealth {
  name: string
  /** Driver kind (`Ads`, `OpcUa`, `ModbusTcp` ...). */
  kind: string
  endpoint: string
  /** `Stopped`, `Connecting`, `Connected` or `Reconnecting`. */
  state: string
  connected: boolean
  lastConnectedAt: string | null
  lastReadAt: string | null
  lastPublishedAt: string | null
  readCount: number
  errorCount: number
  reconnectCount: number
  publishCount: number
  lastError: string | null
  lastErrorAt: string | null
  /** Protocol-specific status, e.g. `ADS state Run`. */
  detail: string | null
  pointsConfigured: number
  pointsGood: number
}

export type PlcDriverTone = 'success' | 'warning' | 'error' | 'neutral'

const pick = (raw: Record<string, any>, key: string): unknown =>
  raw[key] ?? raw[key.charAt(0).toUpperCase() + key.slice(1)]

const str = (v: unknown): string | null => (typeof v === 'string' && v.trim() ? v : null)
const num = (v: unknown): number => (typeof v === 'number' && Number.isFinite(v) ? v : Number(v) || 0)

/** The drivers in `system_metadata.PlcDrivers` (empty when the agent reported none). */
export function plcDriversFromSystemMetadata(meta: Record<string, any> | null | undefined): PlcDriverHealth[] {
  const list = meta && typeof meta === 'object' ? (meta.PlcDrivers ?? meta.plcDrivers) : null
  if (!Array.isArray(list)) return []
  return list.filter(d => d && typeof d === 'object').map((d: Record<string, any>) => {
    const state = str(pick(d, 'state')) || 'Stopped'
    return {
      name: str(pick(d, 'name')) || '(unnamed driver)',
      kind: str(pick(d, 'kind')) || '',
      endpoint: str(pick(d, 'endpoint')) || '',
      state,
      connected: pick(d, 'connected') === true || state === 'Connected',
      lastConnectedAt: str(pick(d, 'lastConnectedAt')),
      lastReadAt: str(pick(d, 'lastReadAt')),
      lastPublishedAt: str(pick(d, 'lastPublishedAt')),
      readCount: num(pick(d, 'readCount')),
      errorCount: num(pick(d, 'errorCount')),
      reconnectCount: num(pick(d, 'reconnectCount')),
      publishCount: num(pick(d, 'publishCount')),
      lastError: str(pick(d, 'lastError')),
      lastErrorAt: str(pick(d, 'lastErrorAt')),
      detail: str(pick(d, 'detail')),
      pointsConfigured: num(pick(d, 'pointsConfigured')),
      pointsGood: num(pick(d, 'pointsGood'))
    }
  })
}

/** Connected with every point good: success; connected with bad points or (re)connecting: warning; stopped / failing: error. */
export function plcDriverTone(d: PlcDriverHealth): PlcDriverTone {
  if (d.state === 'Connected' || d.connected) {
    return d.pointsConfigured > 0 && d.pointsGood < d.pointsConfigured ? 'warning' : 'success'
  }
  if (d.state === 'Connecting') return 'warning'
  if (d.state === 'Reconnecting') return 'error'
  return d.errorCount > 0 ? 'error' : 'neutral'
}
