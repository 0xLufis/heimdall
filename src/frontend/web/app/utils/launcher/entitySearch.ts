/**
 * Client of the global entity search (`GET /api/search` -> backend `GET /api/v1/search`,
 * tenant-scoped there), shared by the launcher's entity providers and the full results page.
 *
 * The station, controller, ticket, people and inventory providers each ask for their own kind;
 * calls made in the same tick for the same text, page size and abort signal are coalesced into one
 * request with all their kinds (`kinds=stations,tickets,...`). Aborting the signal cancels it.
 *
 * Responses are read tolerantly: per-kind paging (`paging.<kind>.hasMore`) is used when the
 * backend sends it; an older backend without it is treated as "more when the page is full".
 */

export type EntityKind = 'stations' | 'controllers' | 'tickets' | 'users' | 'inventory'

export const ENTITY_KINDS: readonly EntityKind[] = ['stations', 'controllers', 'tickets', 'users', 'inventory']

export const ENTITY_SEARCH_URL = '/api/v1/search'
/** Shortest text the backend searches. */
export const MIN_ENTITY_QUERY_LENGTH = 2

export interface EntitySearchPage {
  rows: any[]
  /** Offset of the first row. */
  offset: number
  /** Whether a further page exists. */
  hasMore: boolean
}

export type EntityFetcher = (url: string, options: { signal?: AbortSignal }) => Promise<any>

export function entitySearchUrl(text: string, kinds: readonly EntityKind[], limit: number, offset = 0): string {
  const params = new URLSearchParams()
  params.set('q', text)
  params.set('kinds', kinds.join(','))
  params.set('limit', String(limit))
  if (offset > 0) params.set('offset', String(offset))
  return `${ENTITY_SEARCH_URL}?${params.toString()}`
}

/** One kind's page out of a search response; throws when the response is no search result. */
export function readKindPage(res: any, kind: EntityKind, limit: number, offset = 0): EntitySearchPage {
  if (!res || typeof res !== 'object' || Array.isArray(res) || !Array.isArray(res.kinds)) {
    throw new Error('Unexpected search response')
  }
  const rows = Array.isArray(res[kind]) ? res[kind] : []
  const paging = res.paging?.[kind]
  const hasMore = typeof paging?.hasMore === 'boolean' ? paging.hasMore : rows.length >= limit
  const pageOffset = Number.isFinite(paging?.offset) ? Number(paging.offset) : offset
  return { rows, offset: pageOffset, hasMore }
}

interface Waiter {
  kind: EntityKind
  resolve: (page: EntitySearchPage) => void
  reject: (err: unknown) => void
}

interface Batch {
  text: string
  limit: number
  offset: number
  signal?: AbortSignal
  waiters: Waiter[]
}

export function createEntitySearchClient(fetcher: EntityFetcher) {
  const batches = new Map<string, Batch>()
  let signalIds = new WeakMap<AbortSignal, number>()
  let nextSignalId = 1

  const signalId = (signal?: AbortSignal) => {
    if (!signal) return 0
    let id = signalIds.get(signal)
    if (!id) {
      id = nextSignalId++
      signalIds.set(signal, id)
    }
    return id
  }

  const flush = async (key: string) => {
    const batch = batches.get(key)
    batches.delete(key)
    if (!batch) return
    const kinds = [...new Set(batch.waiters.map(w => w.kind))]
    try {
      const res = await fetcher(entitySearchUrl(batch.text, kinds, batch.limit, batch.offset), { signal: batch.signal })
      for (const waiter of batch.waiters) {
        try {
          waiter.resolve(readKindPage(res, waiter.kind, batch.limit, batch.offset))
        } catch (err) {
          waiter.reject(err)
        }
      }
    } catch (err) {
      for (const waiter of batch.waiters) waiter.reject(err)
    }
  }

  /** One kind's page for `text`; coalesced with the other kinds asked in the same tick. */
  const search = (text: string, kind: EntityKind, options: { limit: number; offset?: number; signal?: AbortSignal }): Promise<EntitySearchPage> => {
    const offset = Math.max(0, Math.floor(options.offset ?? 0))
    const key = [text, options.limit, offset, signalId(options.signal)].join('\u0000')
    return new Promise<EntitySearchPage>((resolve, reject) => {
      if (options.signal?.aborted) {
        reject(new DOMException('Aborted', 'AbortError'))
        return
      }
      let batch = batches.get(key)
      if (!batch) {
        batch = { text, limit: options.limit, offset, signal: options.signal, waiters: [] }
        batches.set(key, batch)
        queueMicrotask(() => { void flush(key) })
      }
      batch.waiters.push({ kind, resolve, reject })
    })
  }

  const reset = () => {
    batches.clear()
    signalIds = new WeakMap()
  }

  return { search, reset }
}

export type EntitySearchClient = ReturnType<typeof createEntitySearchClient>
