/**
 * What the dashboard list pages do with the query parameters they are sent (Vue-free, unit-tested).
 *
 * Stations and controllers have their own pages (`/dashboard/machines/<id>`, `/dashboard/clients/<id>`).
 * The query links that used to open them inside the list (`?id=`, `?tree=`, `?decommission=`,
 * `?selected=`, `?hostname=`) are still accepted: the list pages redirect them (`machinesRedirect`,
 * `clientsRedirect`), so bookmarks, old notifications and QR codes keep working.
 *
 *   /dashboard/machines  ?search=<text>  (redirected: ?id=<uuid>  ?tree=<uuid>  ?decommission=<uuid|identifier>)
 *   /dashboard/tickets   ?query=<text> (alias ?search=)  ?stationId=<machine uuid>  ?handle=<CAD handle>
 *                        ?team=  ?technician=  ?ticketId=  ?create=true
 *   /dashboard/map       ?stationId=<handle>
 *   /dashboard/clients   ?q=<text>  (redirected: ?selected=<id>  ?hostname=<h>)
 *   /dashboard/users     ?q=<text> (aliases ?query=, ?search=)
 *
 * Stations are known by several identifiers (machine uuid, custom identifier, name, floor-plan
 * handle) and tickets store whichever one their creator had, so station matching always goes
 * through the full identifier set of the station.
 */

import { controllerPath, machinePath } from './entityLinks'

const lower = (value: unknown): string => (typeof value === 'string' ? value.trim().toLowerCase() : '')
const same = (a: unknown, b: unknown): boolean => {
  const left = lower(a)
  return left !== '' && left === lower(b)
}

/** First non-empty string of a route query value (repeated parameters arrive as arrays). */
export function queryText(value: unknown): string {
  if (Array.isArray(value)) {
    for (const entry of value) {
      const found = queryText(entry)
      if (found) return found
    }
    return ''
  }
  return typeof value === 'string' ? value.trim() : ''
}

type QueryRecord = Record<string, unknown> | null | undefined

// ── Machines ────────────────────────────────────────────────────────────────

export interface MachineRecordLike {
  id?: string | null
  name?: string | null
  displayName?: string | null
  customIdentifier?: string | null
  pinnedObjectHandle?: string | null
  groupId?: string | null
  lineGroupName?: string | null
  machineType?: string | null
  status?: string | null
  controllers?: Array<{ hostname?: string | null } | null> | null
}

export interface MachinesDeepLink {
  /** Free text for the directory search box. */
  search: string
  /** Station to narrow the directory to. */
  id: string
  /** Station whose workbench (component tree) opens. */
  tree: string
  /** Station whose decommission dialog opens. */
  decommission: string
}

export function parseMachinesQuery(query: QueryRecord): MachinesDeepLink {
  return {
    search: queryText(query?.search) || queryText(query?.query),
    id: queryText(query?.id),
    tree: queryText(query?.tree),
    decommission: queryText(query?.decommission)
  }
}

/**
 * Where an old machines deep link goes now: the station's page (`?tree=` / `?id=`), its lifecycle
 * tab (`?decommission=`); `null` when the query names no station (a plain `?search=` stays a filter
 * of the directory). The page accepts the same references the old links carried (uuid, custom
 * identifier, name, floor-plan handle).
 */
export function machinesRedirect(query: QueryRecord): string | null {
  const link = parseMachinesQuery(query)
  if (link.decommission) return machinePath(link.decommission, 'lifecycle')
  const ref = link.tree || link.id
  return ref ? machinePath(ref) : null
}

/** A station by any of its identifiers: the uuid first, then identifier, name and handle. */
export function findMachineByRef<T extends MachineRecordLike>(machines: readonly T[] | null | undefined, ref: string | null | undefined): T | null {
  const wanted = lower(ref)
  if (!wanted || !machines) return null
  return (
    machines.find(m => lower(m.id) === wanted) ??
    machines.find(m => lower(m.customIdentifier) === wanted) ??
    machines.find(m => lower(m.name) === wanted) ??
    machines.find(m => lower(m.pinnedObjectHandle) === wanted) ??
    null
  )
}

/** Directory text search: names, identifiers, line and controller hostnames; a full id also matches. */
export function machineMatchesText(machine: MachineRecordLike, text: string | null | undefined): boolean {
  const q = lower(text)
  if (!q) return true
  if (lower(machine.id) === q) return true
  const fields = [machine.name, machine.displayName, machine.customIdentifier, machine.pinnedObjectHandle, machine.groupId, machine.lineGroupName]
  if (fields.some(field => lower(field).includes(q))) return true
  return (machine.controllers || []).some(c => lower(c?.hostname).includes(q))
}

export function machineMatchesStatus(machine: MachineRecordLike, statusFilter: string | null | undefined): boolean {
  switch (statusFilter) {
    case 'active_floor':
      return machine.status === 'active' || machine.status === 'maintenance'
    case 'maintenance':
      return machine.status === 'maintenance'
    case 'decommissioned':
      return machine.status === 'decommissioned' || machine.status === 'dismantled'
    default:
      return true
  }
}

export interface MachineDirectoryFilter {
  statusFilter?: string | null
  search?: string | null
  /** Id of the station a `?id=` deep link resolved to; it is shown whatever the other filters say. */
  focusId?: string | null
  isTypeVisible?: (machineType: string | null | undefined) => boolean
}

export function filterMachineDirectory<T extends MachineRecordLike>(machines: readonly T[] | null | undefined, filter: MachineDirectoryFilter = {}): T[] {
  const list = machines || []
  if (filter.focusId) {
    const focused = list.filter(m => m.id === filter.focusId)
    if (focused.length > 0) return focused
  }
  return list.filter(m =>
    machineMatchesStatus(m, filter.statusFilter) &&
    (!filter.isTypeVisible || filter.isTypeVisible(m.machineType)) &&
    machineMatchesText(m, filter.search)
  )
}

// ── Tickets ─────────────────────────────────────────────────────────────────

export interface StationRecordLike {
  id?: string | null
  name?: string | null
  displayName?: string | null
  customIdentifier?: string | null
  pinnedObjectHandle?: string | null
  responsibleTeams?: Array<{ name?: string | null } | null> | null
}

export interface TicketRecordLike {
  id?: string | null
  ticketNumber?: string | null
  title?: string | null
  description?: string | null
  stationId?: string | null
  /** Not part of the ticket contract, but present on some payloads. */
  machineId?: string | null
  stationName?: string | null
  controllerName?: string | null
  assignedTechnicianName?: string | null
  responsibleDepartment?: string | null
  errorCode?: string | null
  tags?: Array<string | null> | null
}

export interface TicketsDeepLink {
  /** Free text (`?query=`, alias `?search=`). */
  text: string
  stationId: string
  handle: string
  team: string
  technician: string
  ticketId: string
  create: boolean
}

export function parseTicketsQuery(query: QueryRecord): TicketsDeepLink {
  return {
    text: queryText(query?.query) || queryText(query?.search),
    stationId: queryText(query?.stationId),
    handle: queryText(query?.handle),
    team: queryText(query?.team),
    technician: queryText(query?.technician),
    ticketId: queryText(query?.ticketId),
    create: queryText(query?.create) === 'true'
  }
}

/** Every identifier a station is known by (lower-cased). */
export function stationIdentifiers(station: StationRecordLike | null | undefined): string[] {
  if (!station) return []
  return [station.id, station.customIdentifier, station.pinnedObjectHandle, station.name].map(lower).filter(Boolean)
}

/**
 * The one station a reference names (a link's `?stationId=`, a scanned QR code, typed text): matched exactly,
 * ignoring case, by machine id first, then custom identifier, floor-plan handle and name. A reference that
 * matches several stations at the first level that matches at all names none (null), so an ambiguous name
 * never picks a station by list order.
 */
export function findStationByRef<T extends StationRecordLike>(stations: readonly T[] | null | undefined, ref: unknown): T | null {
  const wanted = lower(ref)
  if (!wanted) return null
  const levels: Array<(s: T) => unknown> = [s => s.id, s => s.customIdentifier, s => s.pinnedObjectHandle, s => s.name]
  for (const field of levels) {
    const hits = (stations || []).filter(s => lower(field(s)) === wanted)
    if (hits.length === 1) return hits[0]!
    if (hits.length > 1) return null
  }
  return null
}

/**
 * Identifiers a ticket of the requested station can carry: the given values plus, when the
 * station directory knows a station by one of them, all identifiers of that station.
 */
export function stationAliases(refs: ReadonlyArray<string | null | undefined>, stations: readonly StationRecordLike[] | null | undefined = []): Set<string> {
  const aliases = new Set<string>()
  for (const ref of refs) {
    const wanted = lower(ref)
    if (!wanted) continue
    aliases.add(wanted)
    for (const station of stations || []) {
      const ids = stationIdentifiers(station)
      if (ids.includes(wanted)) ids.forEach(id => aliases.add(id))
    }
  }
  return aliases
}

const tagKey = (tag: unknown): string => lower(tag).replace(/^#/, '')

/** Exact identity match against the ticket's station id, machine id or tags (never a substring). */
export function ticketMatchesStation(ticket: TicketRecordLike, aliases: ReadonlySet<string>): boolean {
  if (aliases.size === 0) return false
  if (aliases.has(lower(ticket.stationId)) || aliases.has(lower(ticket.machineId))) return true
  return (ticket.tags || []).some(tag => aliases.has(lower(tag)) || aliases.has(tagKey(tag)))
}

/** Free text: every whitespace-separated term has to occur in one of the ticket's text fields. */
export function ticketMatchesText(ticket: TicketRecordLike, text: string | null | undefined): boolean {
  const terms = lower(text).split(/\s+/).filter(Boolean)
  if (terms.length === 0) return true
  const haystack = [
    ticket.title,
    ticket.ticketNumber,
    ticket.stationName,
    ticket.assignedTechnicianName,
    ticket.description,
    ticket.stationId,
    ticket.controllerName,
    ticket.errorCode,
    ...(ticket.tags || [])
  ].map(lower).filter(Boolean).join('\n')
  return terms.every(term => haystack.includes(term))
}

/**
 * Tickets of a team: tagged with it, raised for it as the responsible department, or reported on
 * a station the team is responsible for (`stationSet`, see `teamStationAliases`).
 */
export function ticketMatchesTeam(ticket: TicketRecordLike, team: string, stationSet: ReadonlySet<string> = new Set()): boolean {
  const wanted = lower(team)
  if (!wanted) return true
  if (lower(ticket.responsibleDepartment) === wanted) return true
  if ((ticket.tags || []).some(tag => lower(tag) === wanted || tagKey(tag) === wanted)) return true
  return ticketMatchesStation(ticket, stationSet)
}

/** Identifiers of all stations a team is responsible for. */
export function teamStationAliases(team: string, stations: readonly StationRecordLike[] | null | undefined = []): Set<string> {
  const aliases = new Set<string>()
  for (const station of stations || []) {
    if ((station.responsibleTeams || []).some(t => same(t?.name, team))) {
      stationIdentifiers(station).forEach(id => aliases.add(id))
    }
  }
  return aliases
}

/** Applies the URL filters of the tickets page; `stations` widens station and team matching. */
export function filterTicketsByDeepLink<T extends TicketRecordLike>(
  tickets: readonly T[] | null | undefined,
  link: Pick<TicketsDeepLink, 'text' | 'stationId' | 'handle' | 'team' | 'technician'>,
  stations: readonly StationRecordLike[] | null | undefined = []
): T[] {
  let list = [...(tickets || [])]

  if (link.stationId || link.handle) {
    const aliases = stationAliases([link.stationId, link.handle], stations)
    list = list.filter(t => ticketMatchesStation(t, aliases))
  }
  if (link.team) {
    const aliases = teamStationAliases(link.team, stations)
    list = list.filter(t => ticketMatchesTeam(t, link.team, aliases))
  }
  if (link.technician) {
    const technician = lower(link.technician)
    list = list.filter(t => lower(t.assignedTechnicianName).includes(technician))
  }
  if (link.text) {
    list = list.filter(t => ticketMatchesText(t, link.text))
  }
  return list
}

/**
 * Older links put a search term into `?stationId=`. Once the station directory is loaded, a value
 * that is no identifier of any station and no station id of any ticket is such a term: it is
 * treated as free text instead of filtering everything away.
 */
export function normalizeTicketsDeepLink<L extends Pick<TicketsDeepLink, 'text' | 'stationId' | 'handle'>>(
  link: L,
  tickets: readonly TicketRecordLike[] | null | undefined,
  stations: readonly StationRecordLike[] | null | undefined
): L {
  if (!link.stationId || link.handle || link.text) return link
  if (!stations || stations.length === 0) return link
  const wanted = lower(link.stationId)
  if (stations.some(s => stationIdentifiers(s).includes(wanted))) return link
  const identity = new Set([wanted])
  if ((tickets || []).some(t => ticketMatchesStation(t, identity))) return link
  return { ...link, stationId: '', text: link.stationId }
}

/** Label of the station a `?stationId=` / `?handle=` filter points at, for the filter chip. */
export function describeStationFilter(link: Pick<TicketsDeepLink, 'stationId' | 'handle'>, stations: readonly StationRecordLike[] | null | undefined = []): string {
  const refs = [link.stationId, link.handle].map(lower).filter(Boolean)
  const station = (stations || []).find(s => stationIdentifiers(s).some(id => refs.includes(id)))
  if (station) return station.displayName || station.name || station.customIdentifier || link.handle || link.stationId
  return link.handle || link.stationId
}

/**
 * Where "Report Incident" on the Tickets page leads: with the list narrowed to one station, the new ticket
 * starts on that station (its machine id and name when the station directory knows it, otherwise the
 * identifier from the URL), as the station page's own "New ticket" link does.
 */
export function newTicketLocation(link: Pick<TicketsDeepLink, 'stationId' | 'handle'>, stations: readonly StationRecordLike[] | null | undefined = []): { path: string; query?: Record<string, string> } {
  const path = '/dashboard/tickets/new'
  const refs = [link.stationId, link.handle].map(lower).filter(Boolean)
  if (refs.length === 0) return { path }
  const station = (stations || []).find(s => stationIdentifiers(s).some(id => refs.includes(id)))
  if (!station) return link.stationId ? { path, query: { stationId: link.stationId } } : { path }
  const query: Record<string, string> = { stationId: station.id || station.customIdentifier || link.stationId || link.handle }
  const name = station.displayName || station.name
  if (name) query.stationName = name
  return { path, query }
}

// ── Plant map ───────────────────────────────────────────────────────────────

export interface PinnedRecordLike {
  id?: string | null
  name?: string | null
  hostname?: string | null
  customIdentifier?: string | null
  pinnedObjectHandle?: string | null
}

export interface MapFocusTarget {
  /** Floor-plan handle to select. */
  handle: string
  /** Name of the station / controller pinned there, when the directories know it. */
  name: string
  /** False while no pinned station or controller is known for the request. */
  resolved: boolean
}

/**
 * Floor-plan handle for a `?stationId=` request. The value is normally a handle, but a machine
 * uuid, identifier, name or a controller id / hostname of a pinned asset is accepted as well.
 */
export function resolveMapFocus(
  ref: string | null | undefined,
  stations: readonly PinnedRecordLike[] | null | undefined = [],
  controllers: readonly PinnedRecordLike[] | null | undefined = []
): MapFocusTarget | null {
  const request = typeof ref === 'string' ? ref.trim() : ''
  if (!request) return null
  const pinned = (list: readonly PinnedRecordLike[] | null | undefined) => (list || []).filter(item => !!item?.pinnedObjectHandle)
  const label = (item: PinnedRecordLike) => item.hostname || item.customIdentifier || item.name || ''

  const hit =
    pinned(stations).find(s => same(s.pinnedObjectHandle, request)) ??
    pinned(controllers).find(c => same(c.pinnedObjectHandle, request)) ??
    pinned(stations).find(s => same(s.id, request) || same(s.customIdentifier, request) || same(s.name, request)) ??
    pinned(controllers).find(c => same(c.id, request) || same(c.hostname, request) || same(c.name, request))

  if (hit) return { handle: hit.pinnedObjectHandle as string, name: label(hit), resolved: true }
  return { handle: request, name: '', resolved: false }
}

// ── Controllers ─────────────────────────────────────────────────────────────

export interface ControllerRecordLike {
  id?: string | null
  hostname?: string | null
}

export interface ControllerSelection<T> {
  /** Controller the query names, when the fleet has exactly one. */
  controller: T | null
  /** Text to filter the fleet by when no controller matched (a searched hostname fragment). */
  filterText: string
  /**
   * The client PCs that carry the hostname the query names, when there are several (a re-imaged PC whose
   * old record stays, an organisation-less record of another agent): the caller lets the user choose, it
   * never picks one. Sorted by hostname, then id. Empty otherwise.
   */
  candidates: T[]
}

const byHostnameThenId = (a: ControllerRecordLike, b: ControllerRecordLike) =>
  String(a.hostname ?? '').localeCompare(String(b.hostname ?? '')) || String(a.id ?? '').localeCompare(String(b.id ?? ''))

/**
 * `?selected=<id>&hostname=<h>`: by id, by hostname, then by a hostname sent as the id. Hostnames are not
 * unique and the fleet list comes in no fixed order, so a hostname that several client PCs carry selects
 * none of them (they come back as `candidates`) instead of whichever is listed first.
 */
export function resolveControllerSelection<T extends ControllerRecordLike>(
  controllers: readonly T[] | null | undefined,
  selected: string | null | undefined,
  hostname: string | null | undefined
): ControllerSelection<T> {
  const list = controllers || []
  const id = typeof selected === 'string' ? selected.trim() : ''
  const host = typeof hostname === 'string' ? hostname.trim() : ''
  const byId = id ? list.find(c => c.id === id) : undefined
  if (byId) return { controller: byId, filterText: '', candidates: [] }
  for (const name of [host, id]) {
    if (!name) continue
    const matches = list.filter(c => same(c.hostname, name))
    if (matches.length === 1) return { controller: matches[0]!, filterText: '', candidates: [] }
    if (matches.length > 1) return { controller: null, filterText: host, candidates: [...matches].sort(byHostnameThenId) }
  }
  return { controller: null, filterText: host, candidates: [] }
}

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

export interface ClientsRedirect {
  /** The controller's page to go to, when the old link names one. */
  path: string | null
  /** Text for the list's filter when the link named no controller (a hostname fragment). */
  filterText: string
  /** True while the fleet has to be loaded before the link can be resolved. */
  pending: boolean
}

/**
 * Where an old clients deep link (`?selected=<id>&hostname=<h>`) goes now. An id goes straight to
 * the controller's page; a hostname is looked up in the fleet first (`controllers` undefined = not
 * loaded yet), because a fragment that names no controller was, and stays, a filter of the list.
 */
export function clientsRedirect<T extends ControllerRecordLike>(
  query: QueryRecord,
  controllers?: readonly T[] | null
): ClientsRedirect {
  const selected = queryText(query?.selected)
  const hostname = queryText(query?.hostname)
  if (!selected && !hostname) return { path: null, filterText: '', pending: false }
  if (GUID.test(selected)) return { path: controllerPath(selected), filterText: '', pending: false }
  if (!controllers) return { path: null, filterText: '', pending: true }
  const { controller, filterText } = resolveControllerSelection(controllers, selected, hostname)
  if (controller?.id) return { path: controllerPath(controller.id), filterText: '', pending: false }
  return { path: null, filterText: filterText || selected, pending: false }
}

export interface UsersDeepLink {
  /** Free text matched against name, e-mail and username. */
  text: string
}

/** `/dashboard/users?q=` (aliases `?query=`, `?search=`): the directory's search box. */
export function parseUsersQuery(query: QueryRecord): UsersDeepLink {
  return { text: queryText(query?.q) || queryText(query?.query) || queryText(query?.search) }
}
