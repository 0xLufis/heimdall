import { describe, it, expect, vi, afterEach } from 'vitest'
import { ref, nextTick } from 'vue'
import { mount } from '@vue/test-utils'
import { mergeTimelines, timelineEntryFromStoredEvent, LIFECYCLE_HISTORY_PAGE } from '~/utils/agentLifecycle'
import { useAgentLifecycleHistory } from '~/composables/useAgentLifecycleHistory'
import AgentLifecycleTimeline from '~/components/controllers/AgentLifecycleTimeline.vue'

// The full lifecycle history comes from GET /api/v1/ClientPc/{id}/agent-events?source=AgentLifecycle.
const PC = '12121212-1212-4212-8212-121212121212'
const stored = (i: number, phase = 'started', extra: Record<string, unknown> = {}) => ({
  id: `e-${i}`, clientPcId: PC, source: 'AgentLifecycle', level: 'Information', message: `m${i}`,
  timestamp: `2026-11-13T08:${String(59 - (i % 60)).padStart(2, '0')}:00`, eventId: null, phase, sessionId: `s-${i}`,
  payload: phase === 'started' ? { agentVersion: '2.4.0', previous: { classification: 'unexpected_shutdown', cause: 'power_loss_or_reset', downtimeSeconds: 300 } } : null,
  ...extra
})

afterEach(() => { delete (globalThis as any).$fetch })

describe('agent lifecycle history', () => {
  it('reads a stored event with its payload (UTC timestamp, previous run, version)', () => {
    const entry = timelineEntryFromStoredEvent(stored(1))!
    expect(entry).toMatchObject({ phase: 'started', at: '2026-11-13T08:58:00Z', sessionId: 's-1', agentVersion: '2.4.0', previousClassification: 'unexpected_shutdown', previousCause: 'power_loss_or_reset', downtimeSeconds: 300 })
    expect(timelineEntryFromStoredEvent(stored(2, 'stopping', { timestamp: '2026-11-13T09:00:00Z', payload: { stop: { reason: 'os_restart', initiator: 'user' } } }))).toMatchObject({ at: '2026-11-13T09:00:00Z', stopReason: 'os_restart', stopInitiator: 'user' })
    expect(timelineEntryFromStoredEvent({ ...stored(3), phase: null })).toBeNull()
  })

  it('merges history, summary and live entries once each, newest first, keeping the richer copy', () => {
    const history = [timelineEntryFromStoredEvent(stored(1))!]
    const summaryCopy = { ...history[0]!, agentVersion: null, previousCause: null, downtimeSeconds: null, at: '2026-11-13T08:58:00.000Z' }
    const live = { ...summaryCopy, phase: 'online', at: '2026-11-13T09:30:00Z', sessionId: 's-1' }
    const merged = mergeTimelines(history, [summaryCopy, live])
    expect(merged.map(e => e.phase)).toEqual(['online', 'started'])
    expect(merged[1]!.agentVersion).toBe('2.4.0')
  })

  it('loads a page through the BFF proxy and pages backwards with the oldest timestamp', async () => {
    const pages = [Array.from({ length: LIFECYCLE_HISTORY_PAGE }, (_, i) => stored(i)), [stored(99, 'connection_lost')]]
    const fetchMock = vi.fn(async () => pages.shift())
    ;(globalThis as any).$fetch = fetchMock
    const id = ref<string | null>(PC)
    const history = useAgentLifecycleHistory(id)
    await vi.waitFor(() => expect(history.entries.value).toHaveLength(LIFECYCLE_HISTORY_PAGE))
    expect(fetchMock).toHaveBeenCalledWith(`/api/proxy/v1/ClientPc/${PC}/agent-events`, { query: { source: 'AgentLifecycle', take: LIFECYCLE_HISTORY_PAGE } })
    expect(history.hasMore.value).toBe(true)
    await history.loadOlder()
    expect((fetchMock.mock.calls[1] as any[])[1].query.before).toBe(stored(LIFECYCLE_HISTORY_PAGE - 1).timestamp)
    expect(history.entries.value).toHaveLength(LIFECYCLE_HISTORY_PAGE + 1)
    expect(history.hasMore.value).toBe(false)
  })

  describe('switching client PCs (review ui-07)', () => {
    const OTHER = '34343434-3434-4434-8434-343434343434'
    /** $fetch whose answers the test releases one by one, per client PC and page. */
    const deferredFetch = () => {
      const pending: Array<{ url: string; before?: string; resolve: (v: unknown) => void; reject: (e: unknown) => void }> = []
      const fetchMock = vi.fn((url: string, options: any) => new Promise((resolve, reject) => { pending.push({ url, before: options?.query?.before, resolve, reject }) }))
      ;(globalThis as any).$fetch = fetchMock
      const take = (pc: string, before?: string) => {
        const i = pending.findIndex(p => p.url.includes(pc) && p.before === before)
        if (i < 0) throw new Error(`no pending request for ${pc} ${before ?? ''}`)
        return pending.splice(i, 1)[0]!
      }
      return { fetchMock, take }
    }
    const settle = async () => { for (let i = 0; i < 5; i++) await Promise.resolve() }

    it('drops the late answer of the PC that is no longer selected', async () => {
      const { take } = deferredFetch()
      const id = ref<string | null>(PC)
      const history = useAgentLifecycleHistory(id)
      id.value = OTHER
      await nextTick()
      take(OTHER).resolve([stored(1, 'stopping', { clientPcId: OTHER, sessionId: 'mine' })])
      await settle()
      take(PC).resolve(Array.from({ length: LIFECYCLE_HISTORY_PAGE }, (_, i) => stored(i)))
      await settle()
      expect(history.entries.value.map(e => e.sessionId)).toEqual(['mine'])
      expect(history.hasMore.value).toBe(false)
      expect(history.loading.value).toBe(false)
    })

    it('drops the late error of the previous PC and shows nothing of it meanwhile', async () => {
      const { take } = deferredFetch()
      const id = ref<string | null>(PC)
      const history = useAgentLifecycleHistory(id)
      take(PC).resolve([stored(1)])
      await settle()
      expect(history.entries.value).toHaveLength(1)
      // A refresh of the first PC is still running when the second is selected.
      void history.load()
      id.value = OTHER
      await nextTick()
      expect(history.entries.value).toEqual([])
      take(PC).reject(Object.assign(new Error('Bad gateway'), { statusCode: 502 }))
      await settle()
      expect(history.error.value).toBeNull()
      expect(history.loading.value).toBe(true)
      take(OTHER).resolve([])
      await settle()
      expect(history.loading.value).toBe(false)
    })

    it('does not append an older page of the previous PC', async () => {
      const { take } = deferredFetch()
      const id = ref<string | null>(PC)
      const history = useAgentLifecycleHistory(id)
      take(PC).resolve(Array.from({ length: LIFECYCLE_HISTORY_PAGE }, (_, i) => stored(i)))
      await settle()
      void history.loadOlder()
      id.value = OTHER
      await nextTick()
      take(OTHER).resolve([stored(1, 'stopping', { clientPcId: OTHER, sessionId: 'mine' })])
      await settle()
      take(PC, stored(LIFECYCLE_HISTORY_PAGE - 1).timestamp).resolve([stored(99, 'connection_lost')])
      await settle()
      expect(history.entries.value.map(e => e.sessionId)).toEqual(['mine'])
    })
  })

  describe('a failed load is said (review ui-12)', () => {
    it('a failed first page is an error to show; a 403 is not', async () => {
      ;(globalThis as any).$fetch = vi.fn(async () => { throw Object.assign(new Error('Bad gateway'), { statusCode: 502, data: { message: 'The Heimdall backend is currently unavailable.' } }) })
      const history = useAgentLifecycleHistory(ref<string | null>(PC))
      await vi.waitFor(() => expect(history.loading.value).toBe(false))
      expect(history.error.value).toBe('The Heimdall backend is currently unavailable.')
      expect(history.olderFailed.value).toBe(false)
      expect(history.entries.value).toEqual([])

      ;(globalThis as any).$fetch = vi.fn(async () => { throw Object.assign(new Error('Forbidden'), { statusCode: 403 }) })
      await history.load()
      expect(history.error.value).toBeNull()

      ;(globalThis as any).$fetch = vi.fn(async () => [stored(1)])
      await history.load()
      expect(history.error.value).toBeNull()
      expect(history.entries.value).toHaveLength(1)
    })

    it('a failed older page keeps the entries shown and can be tried again', async () => {
      const first = Array.from({ length: LIFECYCLE_HISTORY_PAGE }, (_, i) => stored(i))
      const fetchMock = vi.fn(async (_url: string, options: any) => {
        if (!options.query.before) return first
        if (fetchMock.mock.calls.length === 2) throw Object.assign(new Error('timeout'), { statusCode: 504 })
        return [stored(99, 'connection_lost')]
      })
      ;(globalThis as any).$fetch = fetchMock
      const history = useAgentLifecycleHistory(ref<string | null>(PC))
      await vi.waitFor(() => expect(history.entries.value).toHaveLength(LIFECYCLE_HISTORY_PAGE))
      await history.loadOlder()
      expect(history.entries.value).toHaveLength(LIFECYCLE_HISTORY_PAGE)
      expect(history.hasMore.value).toBe(true)
      expect(history.olderFailed.value).toBe(true)
      expect(history.error.value).toBe('timeout')
      await history.loadOlder()
      expect(history.entries.value).toHaveLength(LIFECYCLE_HISTORY_PAGE + 1)
      expect(history.error.value).toBeNull()
      expect(history.olderFailed.value).toBe(false)
    })

    it('the timeline says the stored history could not be loaded, above the summary, and offers a retry', async () => {
      const summary = [timelineEntryFromStoredEvent(stored(1))!]
      const wrapper = mount(AgentLifecycleTimeline, { props: { entries: summary, error: 'The Heimdall backend is currently unavailable.' } })
      const alert = wrapper.get('[data-testid="agent-lifecycle-error"]')
      expect(alert.text()).toContain('The stored lifecycle history could not be loaded; only the agent\'s latest report of each phase is shown.')
      expect(alert.text()).toContain('The Heimdall backend is currently unavailable.')
      expect(wrapper.findAll('[data-testid="agent-lifecycle-entry"]')).toHaveLength(1)
      await wrapper.get('[data-testid="agent-lifecycle-retry"]').trigger('click')
      expect(wrapper.emitted('retry')).toHaveLength(1)

      // Without any entry it does not claim the agent never reported.
      await wrapper.setProps({ entries: [] })
      expect(wrapper.text()).not.toContain('No lifecycle report from this agent yet')
      // An older page that failed: the entries stay, the note sits by "Older reports".
      await wrapper.setProps({ entries: summary, hasMore: true, olderFailed: true, error: 'timeout' })
      expect(wrapper.find('[data-testid="agent-lifecycle-error"]').exists()).toBe(false)
      expect(wrapper.get('[data-testid="agent-lifecycle-older-error"]').text()).toBe('Older reports could not be loaded: timeout')
      expect(wrapper.find('[data-testid="agent-lifecycle-older"]').exists()).toBe(true)
    })
  })

  it('offers older reports in the timeline only when there are more', async () => {
    const entries = [timelineEntryFromStoredEvent(stored(1))!]
    const wrapper = mount(AgentLifecycleTimeline, { props: { entries, hasMore: true } })
    await wrapper.find('[data-testid="agent-lifecycle-older"]').trigger('click')
    expect(wrapper.emitted('load-older')).toHaveLength(1)
    await wrapper.setProps({ hasMore: false })
    await nextTick()
    expect(wrapper.find('[data-testid="agent-lifecycle-older"]').exists()).toBe(false)
  })
})
