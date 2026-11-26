/**
 * Which machine a plant-map pin (a DXF block handle) stands for, and every key its tickets can carry (UI review r10:
 * NV-L1-OP030 had two open tickets but no highlighted pin, because tickets name the machine id and pins only knew the
 * handle). A pin maps to the machine pinned on it, or to the machines of the client PC pinned on it.
 */
export interface PinStation {
  /** The machine id (the station page is /dashboard/machines/<id>); null for a controller pin without a machine. */
  machineId: string | null
  /** Every key a ticket's `stationId` may hold for this pin: machine ids, custom identifiers, names. */
  keys: string[]
}

interface MachineLike { id?: string | null; name?: string | null; customIdentifier?: string | null; pinnedObjectHandle?: string | null }
interface ControllerLike { pinnedObjectHandle?: string | null; controlledMachines?: Array<{ id?: string | null }> | null }

const filled = (v: unknown): v is string => typeof v === 'string' && v.trim() !== ''

/** Pin handle (upper case) → its station; machine pins win over controller pins on the same handle. */
export function pinStationsByHandle(machines: readonly MachineLike[], controllers: readonly ControllerLike[] = []): Record<string, PinStation> {
  const byId = new Map(machines.filter(m => filled(m.id)).map(m => [m.id as string, m]))
  const keysOf = (m: MachineLike) => [m.id, m.customIdentifier, m.name].filter(filled)
  const out: Record<string, PinStation> = {}
  for (const c of controllers) {
    if (!filled(c.pinnedObjectHandle)) continue
    const controlled = (c.controlledMachines ?? []).map(cm => (filled(cm?.id) ? byId.get(cm.id) : undefined)).filter((m): m is MachineLike => !!m)
    out[c.pinnedObjectHandle.toUpperCase()] = { machineId: controlled.length === 1 ? controlled[0]!.id as string : null, keys: controlled.flatMap(keysOf) }
  }
  for (const m of machines) {
    if (!filled(m.pinnedObjectHandle)) continue
    out[m.pinnedObjectHandle.toUpperCase()] = { machineId: filled(m.id) ? m.id : null, keys: keysOf(m) }
  }
  return out
}
