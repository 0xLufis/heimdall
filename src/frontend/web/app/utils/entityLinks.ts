/**
 * Links to Heimdall entities (Vue-free, unit-tested), shared by the right-click menu
 * (`contextMenuActions.ts`), the launcher's entity results, `EntityLink.vue` and every list or
 * cross-link that points at an entity. Each entity kind has its own page:
 *   machine    -> /dashboard/machines/<id>          (id, custom identifier, name or floor-plan handle)
 *   controller -> /dashboard/clients/<id>           (id or hostname)
 *   ticket     -> /dashboard/tickets/<id>
 *   user       -> /dashboard/users/<id>
 *   inventory  -> /dashboard/inventory/<id>
 *   machine group / personnel group / board task -> /dashboard/machine-groups/<id>, /dashboard/personnel-groups/<id>,
 *              /dashboard/tasks/<id | key> (`groupPath`, `taskPath`)
 * The query-parameter forms these replaced (`/dashboard/machines?tree=<id>`,
 * `/dashboard/clients?selected=<id>`) are redirected by the list pages (`deepLinkQueries.ts`).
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

/** Tab of a detail page as its query (`?tab=`); the default tab is the bare path. */
const withTab = (path: string, tab?: string | null) => (tab ? `${path}?tab=${encodeURIComponent(tab)}` : path)

export type MachinePageTab = 'overview' | 'tickets' | 'hardware' | 'twin' | 'coverage' | 'lifecycle'
export type ControllerPageTab = 'overview' | 'agent' | 'software' | 'commands'

/** The station's own page; `ref` is the machine id (or its custom identifier / name / handle). */
export function machinePath(ref: string, tab?: MachinePageTab | null): string {
  return withTab(`/dashboard/machines/${encodeURIComponent(ref)}`, tab && tab !== 'overview' ? tab : null)
}

/** The controller's own page; `ref` is the client PC id (or its hostname). */
export function controllerPath(ref: string, tab?: ControllerPageTab | null): string {
  return withTab(`/dashboard/clients/${encodeURIComponent(ref)}`, tab && tab !== 'overview' ? tab : null)
}

/** A machine group's (line, project, fleet) or a personnel group's (team, crew) own page. */
export function groupPath(kind: 'machine-group' | 'personnel-group', id: string): string {
  return `/dashboard/${kind === 'machine-group' ? 'machine-groups' : 'personnel-groups'}/${encodeURIComponent(id)}`
}

/** A board task's own page; `ref` is the task id or its key (TASK-000012). */
export function taskPath(ref: string): string {
  return `/dashboard/tasks/${encodeURIComponent(ref)}`
}

/** Link to one entity's page. `name` is used when the id is missing (hostname, station name). */
export function buildEntityLink(kind: EntityLinkKind, id: string | undefined | null, name?: string | null): string {
  const safeId = id == null ? '' : String(id)
  const hasId = !isPlaceholderId(safeId)
  const label = name ? String(name) : ''

  switch (kind) {
    case 'machine':
      // Without an id the name is only good for a search of the directory.
      if (hasId) return machinePath(safeId)
      return label ? `/dashboard/machines?search=${encodeURIComponent(label).replace(/%20/g, '+')}` : '/dashboard/machines'
    case 'controller':
      // The controller page resolves a hostname as well as an id.
      return hasId ? controllerPath(safeId) : label ? controllerPath(label) : '/dashboard/clients'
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

/**
 * A record id for display where the data carries no name: its first 8 characters and an ellipsis
 * (`de30de30…`), so it reads as an id and is never mistaken for a name. Pair it with a label that says
 * "id" and the full value as a tooltip; an em dash without a value.
 */
export function shortId(id: string | null | undefined): string {
  const value = (id ?? '').trim()
  if (!value) return '—'
  return value.length > 9 ? `${value.slice(0, 8)}…` : value
}
