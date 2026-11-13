/**
 * Deep links of Heimdall entities (Vue-free, unit-tested), shared by the right-click menu
 * (`contextMenuActions.ts`) and the launcher's entity results.
 *
 * Every entity kind maps to the most specific deep link its page honours:
 *   machine    -> /dashboard/machines?search=<name>&tree=<id>   (opens the station workbench)
 *   controller -> /dashboard/clients?selected=<id>&hostname=<h> (selects the controller)
 *   ticket     -> /dashboard/tickets/<id>
 *   user       -> /dashboard/users/<id>
 *   inventory  -> /dashboard/inventory/<id>
 */

export type EntityLinkKind = 'machine' | 'controller' | 'ticket' | 'inventory' | 'user' | 'telemetry'

const KIND_BY_TYPE: Record<string, EntityLinkKind> = {
  machine: 'machine',
  machines: 'machine',
  station: 'machine',
  stations: 'machine',
  clientpc: 'controller',
  'client-pc': 'controller',
  endpoint: 'controller',
  endpoints: 'controller',
  controller: 'controller',
  controllers: 'controller',
  nodes: 'controller',
  node: 'controller',
  clients: 'controller',
  ticket: 'ticket',
  tickets: 'ticket',
  user: 'user',
  users: 'user',
  telemetry: 'telemetry'
}

/** Placeholder ids of records without an id; they never deep-link. */
const isPlaceholderId = (id: string) => !id || /-unknown$/.test(id)

/** Entity kind of a record: the explicit item type wins over the table it came from; default inventory. */
export function resolveEntityKind(item: { itemType?: string | null; sourceTable?: string | null }): EntityLinkKind {
  const byType = KIND_BY_TYPE[String(item.itemType || '').toLowerCase()]
  if (byType) return byType
  return KIND_BY_TYPE[String(item.sourceTable || '').toLowerCase()] || 'inventory'
}

/** Deep link for one entity. `name` is the label the target page filters / selects by. */
export function buildEntityLink(kind: EntityLinkKind, id: string | undefined | null, name?: string | null): string {
  const safeId = id == null ? '' : String(id)
  const hasId = !isPlaceholderId(safeId)
  const label = name ? String(name) : ''

  switch (kind) {
    case 'machine': {
      const params = new URLSearchParams()
      if (label) params.set('search', label)
      if (hasId) params.set('tree', safeId)
      const qs = params.toString()
      return qs ? `/dashboard/machines?${qs}` : '/dashboard/machines'
    }
    case 'controller': {
      const params = new URLSearchParams()
      if (hasId) params.set('selected', safeId)
      if (label) params.set('hostname', label)
      const qs = params.toString()
      return qs ? `/dashboard/clients?${qs}` : '/dashboard/clients'
    }
    case 'ticket':
      return hasId ? `/dashboard/tickets/${encodeURIComponent(safeId)}` : '/dashboard/tickets'
    case 'user':
      return hasId ? `/dashboard/users/${encodeURIComponent(safeId)}` : '/dashboard/users'
    case 'telemetry':
      return '/dashboard/telemetry?tab=configurations'
    default:
      return hasId ? `/dashboard/inventory/${encodeURIComponent(safeId)}` : '/dashboard/inventory'
  }
}
