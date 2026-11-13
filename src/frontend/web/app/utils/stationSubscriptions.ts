/**
 * Per-station SignalR subscriptions (`MaintenanceHub.SubscribeStations` / `Unsubscribe`).
 *
 * The hub sends station telemetry to the organisation-wide station group by default; a connection
 * that subscribes stations leaves that group and only gets those stations' telemetry (other events
 * are unaffected). One hub connection serves the whole app, so the registry decides for every
 * mounted consumer at once:
 *  - a consumer that shows the whole fleet (map, station grid, telemetry hub) holds `fleet`: the
 *    connection stays organisation-wide while any such holder is mounted;
 *  - otherwise the union of the stations consumers asked for is subscribed;
 *  - nobody asking means organisation-wide too.
 * The server forgets subscriptions with the connection, so after a reconnect the plan is applied
 * from scratch. Only station GUIDs are sent (the hub takes `Guid[]`).
 */

export type SubscriptionPlan = { mode: 'fleet' } | { mode: 'stations'; ids: string[] }

export interface HubSubscriptionCall {
  method: 'SubscribeStations' | 'Unsubscribe'
  /** `null` for `Unsubscribe` means every subscribed station. */
  ids: string[] | null
}

const GUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
/** Same cap as the hub (`MaxStationSubscriptions`). */
export const MAX_STATION_SUBSCRIPTIONS = 500

export class StationSubscriptionRegistry {
  private next = 1
  private holders = new Map<number, string[] | 'fleet'>()

  /** Registers interest in `ids` (non-GUIDs dropped); returns the token to release. */
  acquire(ids: Iterable<string | null | undefined>): number {
    const clean = [...new Set([...ids].filter((id): id is string => !!id && GUID_RE.test(id)).map(id => id.toLowerCase()))]
    const token = this.next++
    this.holders.set(token, clean)
    return token
  }

  /** Registers a consumer that needs every station of the organisation. */
  acquireFleet(): number {
    const token = this.next++
    this.holders.set(token, 'fleet')
    return token
  }

  release(token: number): void {
    this.holders.delete(token)
  }

  plan(): SubscriptionPlan {
    const ids = new Set<string>()
    for (const holder of this.holders.values()) {
      if (holder === 'fleet') return { mode: 'fleet' }
      holder.forEach(id => ids.add(id))
    }
    if (ids.size === 0) return { mode: 'fleet' }
    return { mode: 'stations', ids: [...ids].sort().slice(0, MAX_STATION_SUBSCRIPTIONS) }
  }
}

/**
 * Hub calls that take a connection from `applied` (what it is subscribed to now; empty = scope-wide)
 * to `plan`. Removals first, so the cap is never hit by a swap.
 */
export function subscriptionCalls(applied: ReadonlySet<string>, plan: SubscriptionPlan): HubSubscriptionCall[] {
  if (plan.mode === 'fleet') return applied.size > 0 ? [{ method: 'Unsubscribe', ids: null }] : []
  const wanted = new Set(plan.ids)
  const removed = [...applied].filter(id => !wanted.has(id))
  const added = plan.ids.filter(id => !applied.has(id))
  const calls: HubSubscriptionCall[] = []
  if (removed.length > 0) calls.push({ method: 'Unsubscribe', ids: removed })
  if (added.length > 0) calls.push({ method: 'SubscribeStations', ids: added })
  return calls
}
