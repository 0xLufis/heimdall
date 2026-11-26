import { formatDateTime } from '../dateFormat'
import type { ContextMenuAction, ContextMenuActionKey, ContextMenuContextData } from '~/types/contextMenu'
import type { LauncherAction, LauncherPreviewField, LauncherResult, LauncherResultKind } from '~/types/launcher'
import { buildContextMenuActions, contextCopyValue, primaryLink } from '../contextMenuActions'
import { generateQrUri } from '../qrActionGenerator'
import { enumLabel } from '../enumLabels'
import { shortId } from '../entityLinks'
import { roleLabel } from '../roles'
import type { EntityKind } from './entitySearch'

/**
 * Launcher results of backend search hits (Vue-free, unit-tested).
 *
 * The action panel of an entity is the global right-click menu's (`buildContextMenuActions`), so
 * a station found in the launcher offers the same "Show on plant map", "Create incident ticket",
 * "Live telemetry" ... as its row does anywhere else, plus copy / QR / "Assign to me". The preview
 * pane renders from the hit itself: the backend returns ids, handles and status with every hit.
 *
 * Hit fields the backend may not send yet (older builds) are optional; the rows then show less.
 */

export interface EntityResultEnv {
  /** Page the launcher was opened on (destinations equal to it are left out). */
  currentPath: string
  /** Signed-in user's display name ("Assign to me"). */
  userName?: string
  /** Browser origin for copied links and QR codes ('' on the server). */
  origin: string
  ticketingEnabled: boolean
  telemetryEnabled: boolean
}

const ACTION_ICONS: Record<ContextMenuActionKey, string> = {
  open: 'i-lucide-arrow-right',
  machine: 'i-lucide-factory',
  controller: 'i-lucide-cpu',
  'new-tab': 'i-lucide-external-link',
  'owner-team': 'i-lucide-users',
  'owner-person': 'i-lucide-user',
  map: 'i-lucide-map-pin',
  tickets: 'i-lucide-ticket',
  'create-ticket': 'i-lucide-circle-plus',
  telemetry: 'i-lucide-activity',
  'component-tree': 'i-lucide-network',
  decommission: 'i-lucide-archive-x'
}

const text = (value: unknown): string => (typeof value === 'string' ? value.trim() : typeof value === 'number' ? String(value) : '')
const id = (value: unknown): string => {
  const v = text(value)
  return v && v !== 'null' && v !== 'undefined' && v !== '00000000-0000-0000-0000-000000000000' ? v : ''
}
const opt = (value: unknown): string | undefined => text(value) || undefined

/** Colour of a status / state word. */
export function statusTone(status: string | null | undefined): LauncherPreviewField['tone'] {
  const s = (status || '').toLowerCase()
  if (!s) return 'muted'
  if (/fault|down|error|alarm|offline|critical|stop|escalat|fail|decommission|broken/.test(s)) return 'bad'
  if (/idle|warn|maint|pending|starv|block|high|repair|low stock/.test(s)) return 'warn'
  if (/run|online|ok|active|resolved|closed|done|instorage|in storage|inmachine|new|healthy/.test(s)) return 'ok'
  return 'muted'
}

const field = (label: string, value: unknown, tone?: LauncherPreviewField['tone']): LauncherPreviewField | null => {
  const v = text(value)
  return v ? { label, value: v, ...(tone ? { tone } : {}) } : null
}
const fields = (...list: Array<LauncherPreviewField | null>): LauncherPreviewField[] => list.filter((f): f is LauncherPreviewField => !!f)

const absolute = (env: EntityResultEnv, route: string) => (env.origin ? `${env.origin}${route}` : route)

/** Launcher actions of the context menu entries, minus the primary route and "Open in New Tab". */
function contextActions(context: ContextMenuContextData, env: EntityResultEnv, primaryRoute: string): LauncherAction[] {
  return buildContextMenuActions(context, { currentPath: env.currentPath })
    .filter((a: ContextMenuAction) => a.key !== 'new-tab' && a.route !== primaryRoute)
    .filter((a: ContextMenuAction) => (env.ticketingEnabled || !['tickets', 'create-ticket', 'owner-team', 'owner-person'].includes(a.key)))
    .filter((a: ContextMenuAction) => env.telemetryEnabled || a.key !== 'telemetry')
    .map((a: ContextMenuAction) => ({
      id: a.key,
      label: a.badge ? `${a.label} (${a.badge})` : a.label,
      icon: ACTION_ICONS[a.key],
      route: a.route,
      ...(a.group === 'danger' ? { danger: true } : {})
    }))
}

/** Copy id / copy link / show QR: the utilities every entity offers. */
function utilityActions(context: ContextMenuContextData, env: EntityResultEnv, route: string, qrText: string, title: string): LauncherAction[] {
  const actions: LauncherAction[] = []
  const copyValue = contextCopyValue(context)
  if (copyValue) actions.push({ id: 'copy-id', label: 'Copy ID', icon: 'i-lucide-copy', copy: copyValue })
  actions.push({ id: 'copy-link', label: 'Copy link', icon: 'i-lucide-link', copy: absolute(env, route) })
  actions.push({ id: 'show-qr', label: 'Show QR code', icon: 'i-lucide-qr-code', keepOpen: true, run: ctx => ctx.showQr(qrText, title) })
  return actions
}

/** Orders the panel: primary, secondary (when found), the rest, destructive ones last. */
function orderActions(primary: LauncherAction, rest: LauncherAction[], secondaryId?: string): LauncherAction[] {
  const secondary = secondaryId ? rest.find(a => a.id === secondaryId) : undefined
  const others = rest.filter(a => a !== secondary)
  return [primary, ...(secondary ? [secondary] : []), ...others.filter(a => !a.danger), ...others.filter(a => a.danger)]
}

function result(kind: LauncherResultKind, providerId: string, entityId: string, base: Omit<LauncherResult, 'id' | 'providerId' | 'kind' | 'score' | 'frecencyKey'>): LauncherResult {
  return Object.freeze({
    ...base,
    id: `${providerId}:${entityId}`,
    providerId,
    kind,
    score: 0,
    frecencyKey: `${kind}:${entityId}`
  })
}

const serverScore = (hit: any): number | undefined => {
  const s = Number(hit?.score)
  return Number.isFinite(s) && s > 0 ? Math.min(1, s) : undefined
}

// ------------------------------------------------------------------ stations

export function stationResult(hit: any, env: EntityResultEnv): LauncherResult | null {
  const stationId = id(hit?.id)
  const name = text(hit?.name) || text(hit?.displayName) || text(hit?.customIdentifier)
  if (!stationId || !name) return null
  const displayName = text(hit.displayName)
  const context: ContextMenuContextData = {
    entityType: 'machine',
    entityId: stationId,
    entityName: displayName || name,
    entityCode: opt(hit.customIdentifier),
    handle: opt(hit.pinnedObjectHandle),
    machineId: stationId,
    machineName: name,
    controllerId: id(hit.controllerId) || undefined,
    controllerHostname: opt(hit.controllerHostname)
  }
  const route = primaryLink({ ...context, entityType: 'machine' }) || '/dashboard/machines'
  const primary: LauncherAction = { id: 'open', label: 'Open station', icon: 'i-lucide-arrow-right', route }
  const state = text(hit.operationalState) || text(hit.status)
  const openTickets = Number(hit.openTicketCount)
  const qr = generateQrUri({ action: 'view-station', stationId: text(hit.customIdentifier) || stationId }, env.origin || undefined)
  // The backend names the line when the station's group id is a machine group (`groupName`); otherwise only the id
  // (or a legacy free-text line) is known: shown shortened and marked as an id, never as a made-up name.
  const groupName = text(hit.groupName)
  const groupId = id(hit.groupId)
  return result('station', 'stations', stationId, {
    title: displayName && displayName !== name ? `${name} · ${displayName}` : name,
    subtitle: [enumLabel(hit.machineType, ''), groupName ? `Line ${groupName}` : groupId && `Line id ${shortId(groupId)}`, text(hit.pinnedObjectHandle) && `CAD ${text(hit.pinnedObjectHandle)}`].filter(Boolean).join(' · ') || undefined,
    badge: state ? enumLabel(state) : undefined,
    badgeTone: statusTone(state),
    icon: 'i-lucide-factory',
    baseScore: serverScore(hit),
    searchFields: [name, displayName, text(hit.customIdentifier), text(hit.pinnedObjectHandle), text(hit.machineType), groupName, text(hit.groupId), text(hit.technology)].filter(Boolean),
    exactKeys: [name, text(hit.customIdentifier), text(hit.pinnedObjectHandle)].filter(Boolean),
    actions: orderActions(primary, [...contextActions(context, env, route), ...utilityActions(context, env, route, qr, name)], 'telemetry'),
    preview: {
      title: name,
      subtitle: displayName && displayName !== name ? displayName : enumLabel(hit.machineType, '') || undefined,
      fields: fields(
        field('State', enumLabel(hit.operationalState, ''), statusTone(hit.operationalState)),
        field('Status', enumLabel(hit.status, ''), statusTone(hit.status)),
        field('Station ID', hit.customIdentifier),
        field('CAD handle', hit.pinnedObjectHandle),
        field('Type', enumLabel(hit.machineType, '')),
        groupName ? field('Line', groupName) : field('Line id', groupId && shortId(groupId)),
        field('Technology', enumLabel(hit.technology, '')),
        field('Criticality', text(hit.criticality).replace(/_/g, ' ')),
        field('Controller', hit.controllerHostname),
        Number.isFinite(openTickets) ? field('Open tickets', String(openTickets), openTickets > 0 ? 'warn' : 'ok') : null
      )
    }
  })
}

// ------------------------------------------------------------------ controllers

/** A controller counts as online when it reported within the last 5 minutes (same rule as the fleet page). */
const ONLINE_WINDOW_MS = 5 * 60 * 1000

export function controllerOnline(lastOnline: unknown, now: number = Date.now()): boolean | null {
  const stamp = text(lastOnline)
  if (!stamp) return null
  const at = new Date(stamp).getTime()
  return Number.isFinite(at) ? now - at < ONLINE_WINDOW_MS : null
}

export function controllerResult(hit: any, env: EntityResultEnv, now: number = Date.now()): LauncherResult | null {
  const controllerId = id(hit?.id)
  const hostname = text(hit?.hostname) || text(hit?.name)
  if (!controllerId || !hostname) return null
  const context: ContextMenuContextData = {
    entityType: 'controller',
    entityId: controllerId,
    entityName: hostname,
    handle: opt(hit.pinnedObjectHandle),
    controllerId,
    controllerHostname: hostname,
    machineId: id(hit.stationId) || undefined,
    machineName: opt(hit.stationName)
  }
  const route = primaryLink(context) || '/dashboard/clients'
  const primary: LauncherAction = { id: 'open', label: 'Open controller', icon: 'i-lucide-arrow-right', route }
  const online = controllerOnline(hit.lastOnline, now)
  const state = online === null ? '' : online ? 'Online' : 'Offline'
  return result('controller', 'controllers', controllerId, {
    title: hostname,
    subtitle: [text(hit.ipAddress), text(hit.macAddress), text(hit.stationName) && `Station ${text(hit.stationName)}`].filter(Boolean).join(' · ') || undefined,
    badge: state || undefined,
    badgeTone: statusTone(state),
    icon: 'i-lucide-cpu',
    baseScore: serverScore(hit),
    searchFields: [hostname, text(hit.name), text(hit.ipAddress), text(hit.macAddress), text(hit.machineIdentifier), text(hit.stationName)].filter(Boolean),
    exactKeys: [hostname, text(hit.ipAddress), text(hit.macAddress), text(hit.pinnedObjectHandle)].filter(Boolean),
    actions: orderActions(primary, [...contextActions(context, env, route), ...utilityActions(context, env, route, absolute(env, route), hostname)], 'telemetry'),
    preview: {
      title: hostname,
      subtitle: text(hit.name) && text(hit.name) !== hostname ? text(hit.name) : undefined,
      fields: fields(
        field('Health', state, statusTone(state)),
        field('Last seen', text(hit.lastOnline) ? formatDateTime(text(hit.lastOnline)) : ''),
        field('IP address', hit.ipAddress),
        field('MAC address', hit.macAddress),
        field('Machine ID', hit.machineIdentifier),
        field('CAD handle', hit.pinnedObjectHandle),
        field('Station', hit.stationName)
      )
    }
  })
}

// ------------------------------------------------------------------ tickets

const CLOSED_TICKET = /^(resolved|closed)$/i

/** Identifiers a ticket number answers to: `TKT-000042`, `000042` and `42`. */
export function ticketNumberKeys(ticketNumber: string): string[] {
  const number = text(ticketNumber)
  if (!number) return []
  const keys = [number]
  const digits = /(\d+)$/.exec(number)?.[1]
  if (digits) {
    keys.push(digits)
    const plain = String(Number(digits))
    if (plain !== digits) keys.push(plain)
  }
  return keys
}

export function ticketResult(hit: any, env: EntityResultEnv): LauncherResult | null {
  const ticketId = id(hit?.id)
  if (!ticketId) return null
  const number = text(hit.ticketNumber)
  const title = text(hit.title) || number || 'Ticket'
  const status = text(hit.status)
  const assignee = text(hit.assignedTechnicianName) || text(hit.reservedBy)
  const context: ContextMenuContextData = {
    entityType: 'ticket',
    entityId: ticketId,
    entityName: title,
    entityCode: number || undefined,
    machineId: id(hit.stationId) || undefined,
    machineName: opt(hit.stationName),
    handle: opt(hit.stationHandle),
    controllerId: id(hit.controllerId) || undefined,
    controllerHostname: opt(hit.controllerHostname),
    ...(assignee ? { ownerPerson: { name: assignee } } : {})
  }
  const route = primaryLink(context) || `/dashboard/tickets/${encodeURIComponent(ticketId)}`
  const primary: LauncherAction = { id: 'open', label: 'Open ticket', icon: 'i-lucide-arrow-right', route }
  const extra: LauncherAction[] = []
  if (env.userName && !CLOSED_TICKET.test(status) && assignee.toLowerCase() !== env.userName.toLowerCase()) {
    const userName = env.userName
    extra.push({
      id: 'assign-to-me',
      label: 'Assign to me',
      icon: 'i-lucide-user-check',
      run: async (ctx) => {
        try {
          await ctx.request(`/api/tickets/${encodeURIComponent(ticketId)}/reserve`, { method: 'POST', body: { technician: userName } })
          ctx.notify(`${number || title} is assigned to you.`)
        } catch {
          ctx.notify(`${number || title} could not be assigned.`, 'error')
        }
      }
    })
  }
  const qr = generateQrUri({ action: 'view-ticket', ticketId }, env.origin || undefined)
  const sla = text(hit.slaDueAt)
  return result('ticket', 'tickets', ticketId, {
    title,
    subtitle: [number, text(hit.stationName), text(hit.priority), assignee && `@${assignee}`].filter(Boolean).join(' · ') || undefined,
    badge: status ? enumLabel(status) : undefined,
    badgeTone: hit.isLineStop ? 'bad' : statusTone(status),
    icon: hit.isLineStop ? 'i-lucide-octagon-alert' : 'i-lucide-ticket',
    baseScore: serverScore(hit),
    searchFields: [title, number, text(hit.stationName), assignee].filter(Boolean),
    exactKeys: ticketNumberKeys(number),
    actions: orderActions(primary, [...extra, ...contextActions(context, env, route), ...utilityActions(context, env, route, qr, number || title)], 'machine'),
    preview: {
      title,
      subtitle: number || undefined,
      fields: fields(
        field('Status', enumLabel(status, ''), statusTone(status)),
        field('Priority', hit.priority, statusTone(hit.priority)),
        hit.isLineStop ? field('Line stop', 'Yes', 'bad') : null,
        field('Station', hit.stationName),
        field('Assignee', assignee || 'Unassigned', assignee ? undefined : 'muted'),
        field('Created', text(hit.createdAt) ? formatDateTime(text(hit.createdAt)) : ''),
        field('SLA due', sla ? formatDateTime(sla) : '')
      )
    }
  })
}

// ------------------------------------------------------------------ people

export function userResult(hit: any, env: EntityResultEnv): LauncherResult | null {
  const userId = id(hit?.id)
  const name = text(hit?.name) || text(hit?.email)
  if (!userId || !name) return null
  const email = text(hit.email)
  const context: ContextMenuContextData = { entityType: 'user', entityId: userId, entityName: name, entityCode: email || undefined }
  const route = primaryLink(context) || `/dashboard/users/${encodeURIComponent(userId)}`
  const primary: LauncherAction = { id: 'open', label: 'Open profile', icon: 'i-lucide-arrow-right', route }
  const extra: LauncherAction[] = email ? [{ id: 'copy-email', label: 'Copy e-mail', icon: 'i-lucide-mail', copy: email }] : []
  return result('user', 'people', userId, {
    title: name,
    subtitle: [email !== name ? email : '', text(hit.role)].filter(Boolean).join(' · ') || undefined,
    badge: text(hit.role) ? roleLabel(text(hit.role)) : undefined,
    badgeTone: 'muted',
    icon: 'i-lucide-user',
    baseScore: serverScore(hit),
    searchFields: [name, email].filter(Boolean),
    exactKeys: email ? [email] : [],
    actions: orderActions(primary, [...extra, ...contextActions(context, env, route), { id: 'copy-link', label: 'Copy link', icon: 'i-lucide-link', copy: absolute(env, route) }], 'owner-person'),
    preview: { title: name, subtitle: email || undefined, fields: fields(field('E-mail', email), field('Role', hit.role)) }
  })
}

// ------------------------------------------------------------------ inventory

export function inventoryResult(hit: any, env: EntityResultEnv): LauncherResult | null {
  const itemId = id(hit?.id)
  const name = text(hit?.displayName) || text(hit?.name)
  if (!itemId || !name) return null
  const stock = Number(hit.stockQuantity)
  const min = Number(hit.minStockThreshold)
  const hasStock = hit.isStockItem && Number.isFinite(stock)
  const low = hasStock && Number.isFinite(min) && stock <= min
  const context: ContextMenuContextData = {
    entityType: 'inventory',
    entityId: itemId,
    entityName: name,
    entityCode: opt(hit.serialNumber),
    machineId: id(hit.machineId) || undefined,
    machineName: opt(hit.machineName)
  }
  const route = primaryLink(context) || `/dashboard/inventory/${encodeURIComponent(itemId)}`
  const primary: LauncherAction = { id: 'open', label: 'Open item', icon: 'i-lucide-arrow-right', route }
  const status = text(hit.equipmentStatus).replace(/([a-z])([A-Z])/g, '$1 $2')
  return result('inventory', 'inventory', itemId, {
    title: name,
    subtitle: [text(hit.manufacturerName), text(hit.serialNumber) && `SN ${text(hit.serialNumber)}`, text(hit.storageLocation)].filter(Boolean).join(' · ') || undefined,
    badge: hasStock ? `${stock} in stock` : status ? enumLabel(status) : undefined,
    badgeTone: low ? 'warn' : hasStock ? 'ok' : statusTone(status),
    icon: 'i-lucide-package',
    baseScore: serverScore(hit),
    searchFields: [name, text(hit.name), text(hit.serialNumber), text(hit.manufacturerName), text(hit.storageLocation)].filter(Boolean),
    exactKeys: [text(hit.serialNumber)].filter(Boolean),
    actions: orderActions(primary, [...contextActions(context, env, route), ...utilityActions(context, env, route, absolute(env, route), name)], 'machine'),
    preview: {
      title: name,
      subtitle: text(hit.itemType).replace(/([a-z])([A-Z])/g, '$1 $2') || undefined,
      fields: fields(
        hasStock ? field('Stock', Number.isFinite(min) ? `${stock} (min ${min})` : String(stock), low ? 'warn' : 'ok') : null,
        field('Status', enumLabel(status, ''), statusTone(status)),
        field('Condition', hit.condition),
        field('Manufacturer', hit.manufacturerName),
        field('Serial number', hit.serialNumber),
        field('Location', hit.storageLocation),
        field('Installed in', hit.machineName)
      )
    }
  })
}

/** Mapper of each backend kind. */
export const ENTITY_RESULT_MAPPERS: Record<EntityKind, (hit: any, env: EntityResultEnv) => LauncherResult | null> = {
  stations: stationResult,
  controllers: (hit, env) => controllerResult(hit, env),
  tickets: ticketResult,
  users: userResult,
  inventory: inventoryResult
}
