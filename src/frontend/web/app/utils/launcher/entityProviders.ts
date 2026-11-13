import type { LauncherMatchContext, LauncherProvider, LauncherQuery, LauncherResult, LauncherResultKind, LauncherScopeId } from '~/types/launcher'
import { parseQrUri } from '../qrActionGenerator'
import { MIN_ENTITY_QUERY_LENGTH, type EntityKind, type EntitySearchClient } from './entitySearch'
import { ENTITY_RESULT_MAPPERS, type EntityResultEnv } from './entityResults'

/**
 * Remote launcher providers of the backend's entity kinds (Vue-free, unit-tested). Each asks the
 * shared, request-coalescing search client for its own kind, so one query costs one request.
 * Below the backend's minimum length a scoped provider shows the user's recent items of its kind.
 */

/** Hits per kind in a global query, and when the query is scoped to the kind. */
export const GLOBAL_ENTITY_LIMIT = 5
export const SCOPED_ENTITY_LIMIT = 25
const RECENT_LIMIT = 10

interface EntityProviderDef {
  id: string
  kind: EntityKind
  label: string
  scope: LauncherScopeId
  resultKind: LauncherResultKind
  order: number
  module?: 'ticketing' | 'inventory'
}

export const ENTITY_PROVIDER_DEFS: readonly EntityProviderDef[] = [
  { id: 'stations', kind: 'stations', label: 'Stations', scope: 'stations', resultKind: 'station', order: 10 },
  { id: 'tickets', kind: 'tickets', label: 'Tickets', scope: 'tickets', resultKind: 'ticket', order: 20, module: 'ticketing' },
  { id: 'controllers', kind: 'controllers', label: 'Controllers', scope: 'controllers', resultKind: 'controller', order: 30 },
  { id: 'people', kind: 'users', label: 'People', scope: 'people', resultKind: 'user', order: 40 },
  { id: 'inventory', kind: 'inventory', label: 'Inventory', scope: 'inventory', resultKind: 'inventory', order: 50, module: 'inventory' }
]

export function entityEnv(context: LauncherMatchContext): EntityResultEnv {
  return {
    currentPath: (context.currentRoute || '').split('?')[0] || '',
    userName: context.userName,
    origin: context.origin,
    ticketingEnabled: context.isModuleEnabled('ticketing'),
    telemetryEnabled: context.isModuleEnabled('telemetry')
  }
}

/** Link of the full results page of a query, optionally of one kind. */
export function searchPageRoute(text: string, kind?: EntityKind): string {
  const params = new URLSearchParams()
  params.set('q', text)
  if (kind) params.set('kind', kind)
  return `/dashboard/search?${params.toString()}`
}

/** Text that is a scanned Heimdall QR payload (an action URL or `heimdall://` link). */
const looksLikeQrPayload = (text: string) => /^heimdall:\/\//i.test(text) || /^https?:\/\/\S+\/(mobile\/action|dashboard\/)/i.test(text)

/** The result a scanned QR payload opens, or null when the text is none. */
export function qrPayloadResult(text: string): LauncherResult | null {
  if (!looksLikeQrPayload(text)) return null
  const params = parseQrUri(text)
  if (!params) return null
  let route: string
  let title: string
  if (params.action === 'view-ticket' && params.ticketId) {
    route = `/dashboard/tickets/${encodeURIComponent(params.ticketId)}`
    title = 'Open the ticket of this QR code'
  } else {
    const query = new URLSearchParams()
    for (const [key, value] of Object.entries(params)) if (value) query.set(key, String(value))
    route = `/mobile/action?${query.toString()}`
    title = `Run QR action: ${params.action.replace(/-/g, ' ')}`
  }
  return Object.freeze({
    id: `qr:${route}`,
    providerId: 'tickets',
    kind: 'qr' as const,
    title,
    subtitle: [params.stationId && `Station ${params.stationId}`, params.ticketId && `Ticket ${params.ticketId}`].filter(Boolean).join(' · ') || undefined,
    icon: 'i-lucide-qr-code',
    score: 0,
    baseScore: 1,
    searchFields: [],
    actions: [{ id: 'open', label: 'Open', icon: 'i-lucide-arrow-right', route }]
  })
}

export function createEntityProvider(def: EntityProviderDef, client: EntitySearchClient): LauncherProvider {
  return {
    id: def.id,
    label: def.label,
    scope: def.scope,
    remote: true,
    weight: 1,
    minQueryLength: MIN_ENTITY_QUERY_LENGTH,
    order: def.order,
    match(query: LauncherQuery, signal: AbortSignal, context: LauncherMatchContext) {
      if (def.module && !context.isModuleEnabled(def.module)) return []
      if (def.kind === 'tickets') {
        const qr = qrPayloadResult(query.text)
        if (qr) return [qr]
      }
      if (query.text.length < MIN_ENTITY_QUERY_LENGTH) return query.scope ? context.recent(def.resultKind, RECENT_LIMIT) : []
      const env = entityEnv(context)
      const mapper = ENTITY_RESULT_MAPPERS[def.kind]
      return client
        .search(query.text, def.kind, { limit: context.scoped ? SCOPED_ENTITY_LIMIT : GLOBAL_ENTITY_LIMIT, signal })
        .then(page => page.rows.map(hit => mapper(hit, env)).filter((r): r is LauncherResult => !!r))
    },
    showAllRoute: query => (query.text.length >= MIN_ENTITY_QUERY_LENGTH ? searchPageRoute(query.text, def.kind) : undefined)
  }
}

export function createEntityProviders(client: EntitySearchClient): LauncherProvider[] {
  return ENTITY_PROVIDER_DEFS.map(def => createEntityProvider(def, client))
}
