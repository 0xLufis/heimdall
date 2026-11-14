import { computed, ref, shallowRef, toValue, watch, type MaybeRefOrGetter } from 'vue'
import type { MaintenanceTicket } from '~/types/maintenance'
import { fetchErrorMessage } from '~/utils/fetchError'

/**
 * Above this many tickets the ticket list and the kanban columns read server pages
 * (`GET /api/tickets/page`) instead of slicing the full list in the browser. Below it they keep the
 * full-list behaviour (instant filters, no extra requests).
 */
export const TICKET_SERVER_PAGING_THRESHOLD = 500

export interface TicketPageFilters {
  status?: string
  priority?: string
  group?: string
  q?: string
  sort?: 'lifecycle' | 'created' | 'priority' | 'sla' | 'title'
  dir?: 'asc' | 'desc'
}

interface TicketPageResponse {
  items: MaintenanceTicket[]
  nextCursor: string | null
  total: number
  countsByStatus: Record<string, number>
  pagedBy: 'backend' | 'bff'
}

/**
 * Tickets a page at a time while `enabled` is true: `items` are the pages loaded so far, `total` the
 * size of the filtered list, `countsByStatus` the tickets per status without the status filter (the
 * kanban headers). A filter change starts at page one; answers of superseded requests are dropped.
 */
export function useTicketPages(
  filters: MaybeRefOrGetter<TicketPageFilters>,
  options: { pageSize: number; enabled: MaybeRefOrGetter<boolean> }
) {
  const items = shallowRef<MaintenanceTicket[]>([])
  const total = ref(0)
  const countsByStatus = ref<Record<string, number>>({})
  const nextCursor = ref<string | null>(null)
  const loading = ref(false)
  const error = ref<string | null>(null)
  let generation = 0

  const request = (limit: number, cursor?: string | null) => {
    const f = toValue(filters)
    return $fetch<TicketPageResponse>('/api/tickets/page', {
      params: {
        limit,
        cursor: cursor || undefined,
        status: f.status && f.status !== 'all' ? f.status : undefined,
        priority: f.priority && f.priority !== 'all' ? f.priority : undefined,
        group: f.group && f.group !== 'all' ? f.group : undefined,
        q: f.q?.trim() || undefined,
        sort: f.sort,
        dir: f.dir
      }
    })
  }

  const accept = (page: TicketPageResponse) => {
    total.value = page.total
    countsByStatus.value = page.countsByStatus ?? {}
    nextCursor.value = page.nextCursor
  }

  /** The first pages again, as many rows as are loaded now (live updates keep the scroll depth). */
  const reload = async () => {
    if (!toValue(options.enabled)) return
    const mine = ++generation
    loading.value = items.value.length === 0
    error.value = null
    try {
      const page = await request(Math.max(options.pageSize, Math.min(200, items.value.length)))
      if (mine !== generation) return
      items.value = page.items || []
      accept(page)
    } catch (caught) {
      if (mine === generation) error.value = fetchErrorMessage(caught, 'The tickets could not be loaded.')
    } finally {
      if (mine === generation) loading.value = false
    }
  }

  const loadMore = async () => {
    if (!toValue(options.enabled) || !nextCursor.value || loading.value) return
    const mine = generation
    const cursor = nextCursor.value
    loading.value = true
    try {
      const page = await request(options.pageSize, cursor)
      if (mine !== generation || cursor !== nextCursor.value) return
      items.value = [...items.value, ...(page.items || [])]
      accept(page)
    } catch (caught) {
      if (mine === generation) error.value = fetchErrorMessage(caught, 'More tickets could not be loaded.')
    } finally {
      if (mine === generation) loading.value = false
    }
  }

  const remaining = computed(() => Math.max(0, total.value - items.value.length))

  watch(() => [JSON.stringify(toValue(filters)), toValue(options.enabled)], () => {
    items.value = []
    nextCursor.value = null
    void reload()
  }, { immediate: true })

  return { items, total, countsByStatus, remaining, loading, error, reload, loadMore }
}
