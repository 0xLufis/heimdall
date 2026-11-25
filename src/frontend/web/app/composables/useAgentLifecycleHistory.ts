import { apiV1 } from '~/utils/apiV1'
import { ref, watch, type Ref } from 'vue'
import { LIFECYCLE_HISTORY_PAGE, timelineEntryFromStoredEvent, type AgentLifecycleTimelineEntry } from '~/utils/agentLifecycle'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'

interface HistoryPage {
  entries: AgentLifecycleTimelineEntry[]
  hasMore: boolean
  /** Oldest stored event's raw timestamp: the `before` cursor of the next page (null when none). */
  cursor: string | null
}

/**
 * The full agent lifecycle history of one client PC, newest first, paged backwards
 * (`GET /api/v1/ClientPc/{id}/agent-events?source=AgentLifecycle&take=50&before=`, called
 * directly as the signed-in user). Per caller, no shared state.
 *
 * One caller can switch client PCs (the Clients map peek card is reused): every load belongs to a
 * request generation, and the answer or error of an earlier one (another PC, or a load a newer one
 * replaced) is dropped instead of being shown under the PC now selected.
 *
 * `error` says why the stored history could not be read (null for none, and for a 403: no access is
 * not a failure to retry); `olderFailed` tells an older page that failed (the entries shown stay) from
 * a first page that failed (no stored history shown at all). Callers show it (AgentLifecycleTimeline).
 */
export function useAgentLifecycleHistory(clientPcId: Ref<string | null | undefined>) {
  const entries = ref<AgentLifecycleTimelineEntry[]>([])
  const loading = ref(false)
  const error = ref<string | null>(null)
  const hasMore = ref(false)
  const olderFailed = ref(false)
  let cursor: string | null = null
  let generation = 0

  async function fetchPage(id: string | null | undefined, before: string | null): Promise<HistoryPage> {
    if (!id) return { entries: [], hasMore: false, cursor: null }
    const rows = await apiV1<any[]>(`ClientPc/${encodeURIComponent(id)}/agent-events`, {
      query: { source: 'AgentLifecycle', take: LIFECYCLE_HISTORY_PAGE, ...(before ? { before } : {}) }
    })
    const list = Array.isArray(rows) ? rows : []
    const last = list.at(-1)
    return {
      entries: list.map(timelineEntryFromStoredEvent).filter((e): e is AgentLifecycleTimelineEntry => e !== null),
      hasMore: list.length >= LIFECYCLE_HISTORY_PAGE,
      cursor: last ? String(last.timestamp ?? last.Timestamp ?? '') || null : null
    }
  }

  async function load() {
    const run = ++generation
    const id = clientPcId.value
    loading.value = true
    error.value = null
    olderFailed.value = false
    try {
      const page = await fetchPage(id, null)
      if (run !== generation) return
      entries.value = page.entries
      hasMore.value = page.hasMore
      cursor = page.cursor
    } catch (caught) {
      if (run !== generation) return
      const err = asFetchError(caught)
      entries.value = []
      hasMore.value = false
      cursor = null
      error.value = err?.statusCode === 403 ? null : (fetchErrorMessage(err, 'Lifecycle history unavailable'))
    } finally {
      if (run === generation) loading.value = false
    }
  }

  async function loadOlder() {
    if (!hasMore.value || !cursor || loading.value) return
    const run = generation
    const id = clientPcId.value
    loading.value = true
    error.value = null
    olderFailed.value = false
    try {
      const page = await fetchPage(id, cursor)
      if (run !== generation) return
      entries.value = [...entries.value, ...page.entries]
      hasMore.value = page.hasMore
      cursor = page.cursor ?? cursor
    } catch (caught) {
      if (run !== generation) return
      // The entries already shown stay; "Older reports" tries the same page again.
      const err = asFetchError(caught)
      error.value = fetchErrorMessage(err, 'Lifecycle history unavailable')
      olderFailed.value = true
    } finally {
      if (run === generation) loading.value = false
    }
  }

  // Another client PC: nothing of the previous one stays on screen while its history loads.
  function switchTo() {
    entries.value = []
    hasMore.value = false
    cursor = null
    error.value = null
    olderFailed.value = false
    return load()
  }

  watch(clientPcId, switchTo, { immediate: true })
  return { entries, loading, error, olderFailed, hasMore, load, loadOlder }
}
