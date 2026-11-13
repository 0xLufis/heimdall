import { ref, watch, type Ref } from 'vue'
import { LIFECYCLE_HISTORY_PAGE, timelineEntryFromStoredEvent, type AgentLifecycleTimelineEntry } from '~/utils/agentLifecycle'
import { asFetchError } from '~/utils/fetchError'

/**
 * The full agent lifecycle history of one client PC, newest first, paged backwards
 * (`GET /api/v1/ClientPc/{id}/agent-events?source=AgentLifecycle&take=50&before=`, through the
 * generic BFF proxy as the caller). Per caller, no shared state.
 */
export function useAgentLifecycleHistory(clientPcId: Ref<string | null | undefined>) {
  const entries = ref<AgentLifecycleTimelineEntry[]>([])
  const loading = ref(false)
  const error = ref<string | null>(null)
  const hasMore = ref(false)
  /** Oldest stored event's raw timestamp: the `before` cursor of the next page. */
  let cursor: string | null = null

  async function fetchPage(before: string | null) {
    const id = clientPcId.value
    if (!id) return []
    const rows = await $fetch<any[]>(`/api/proxy/v1/ClientPc/${encodeURIComponent(id)}/agent-events`, {
      query: { source: 'AgentLifecycle', take: LIFECYCLE_HISTORY_PAGE, ...(before ? { before } : {}) }
    })
    const list = Array.isArray(rows) ? rows : []
    hasMore.value = list.length >= LIFECYCLE_HISTORY_PAGE
    const last = list.at(-1)
    cursor = last ? String(last.timestamp ?? last.Timestamp ?? '') || cursor : cursor
    return list.map(timelineEntryFromStoredEvent).filter((e): e is AgentLifecycleTimelineEntry => e !== null)
  }

  async function load() {
    loading.value = true
    error.value = null
    cursor = null
    try {
      entries.value = await fetchPage(null)
    } catch (caught) {
      const err = asFetchError(caught)
      entries.value = []
      hasMore.value = false
      error.value = err?.statusCode === 403 ? null : (err?.data?.message || err?.message || 'Lifecycle history unavailable')
    } finally {
      loading.value = false
    }
  }

  async function loadOlder() {
    if (!hasMore.value || !cursor || loading.value) return
    loading.value = true
    try {
      entries.value = [...entries.value, ...(await fetchPage(cursor))]
    } catch (caught) {
      const err = asFetchError(caught)
      error.value = err?.data?.message || err?.message || 'Lifecycle history unavailable'
    } finally {
      loading.value = false
    }
  }

  watch(clientPcId, load, { immediate: true })
  return { entries, loading, error, hasMore, load, loadOlder }
}
