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
