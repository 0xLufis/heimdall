import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import { AGENT_CLOCK_TOLERANCE_SECONDS, agentClockOffset, agentClockSkew, clockOffsetAmount } from '~/utils/agentClock'
import { agentEventSourceLabel } from '~/utils/agentEvents'
import AgentClockWarning from '~/components/controllers/AgentClockWarning.vue'
import ControllerCard from '~/components/controllers/ControllerCard.vue'
import ControllerTable from '~/components/controllers/ControllerTable.vue'
import ControllerTelemetryCard from '~/components/controllers/ControllerTelemetryCard.vue'

/**
 * The agent clock offset the backend lists per client PC (`agentClockOffsetSeconds`, review sweep-06): shown
 * where it is beyond what signed commands allow, with the hint that the agent rejects them until its clock is
 * synchronised; nothing when it is unknown (null) or within the tolerance. And the event lists name the
 * `AgentClock` and `AgentCommand` events the backend records (follow-up agent-clock-ui).
 */
const repo = path.resolve(__dirname, '../../..')
const stubs = {
  NuxtLink: { props: ['to'], template: '<a :data-to="JSON.stringify(to)"><slot /></a>' },
  Badge: { template: '<span><slot /></span>' }
}
const EIGHT_HOURS_AHEAD = -(7 * 3600 + 59 * 60)

describe('agent clock offset', () => {
  it('uses the backend\'s command tolerance (CommandEnvelope.MaxClockSkew, AgentClock.Tolerance)', () => {
    const envelope = fs.readFileSync(path.join(repo, 'src/shared/Heimdall.Contracts/Security/CommandEnvelope.cs'), 'utf8')
    const minutes = Number(/MaxClockSkew\s*=\s*TimeSpan\.FromMinutes\((\d+)\)/.exec(envelope)?.[1])
    expect(minutes * 60).toBe(AGENT_CLOCK_TOLERANCE_SECONDS)
    const clock = fs.readFileSync(path.join(repo, 'src/backend/Heimdall.Backend.Api/Services/AgentClock.cs'), 'utf8')
    expect(clock).toMatch(/Tolerance\s*=\s*CommandEnvelope\.MaxClockSkew/)
    // Flagged strictly beyond it, either way.
    expect(clock).toMatch(/Offset\.Duration\(\)\s*>\s*Tolerance/)
  })

  it('says nothing for an unknown offset or one within the tolerance', () => {
    for (const value of [null, undefined, Number.NaN, '600', 0, 42, -42, 300, -300]) expect(agentClockSkew(value)).toBeNull()
    expect(agentClockOffset(null)).toBeNull()
    expect(agentClockOffset('-600')).toBeNull()
    expect(agentClockOffset(-600)).toBe(-600)
  })

  it('words an offset beyond the tolerance like the backend, with the hint that commands are rejected', () => {
    const behind = agentClockSkew(603)!
    expect(behind).toMatchObject({ offsetSeconds: 603, behind: true, label: 'Clock 10 min 3 s behind' })
    expect(behind.hint).toMatch(/rejects signed commands as issued in the future until its clock is synchronised \(NTP\)/)
    expect(behind.hint).toContain('5 min of difference are allowed')
    const ahead = agentClockSkew(EIGHT_HOURS_AHEAD)!
    expect(ahead).toMatchObject({ behind: false, label: 'Clock 7 h 59 min ahead' })
    expect(ahead.hint).toMatch(/rejects signed commands as expired 7 h 59 min early until its clock is synchronised \(NTP\)/)
    expect(agentClockSkew(301)!.label).toBe('Clock 5 min 1 s behind')
    expect(clockOffsetAmount(-90061)).toBe('25 h 1 min')
  })

  it('names the events the backend records for clocks and command outcomes', () => {
    expect(agentEventSourceLabel('AgentClock')).toBe('Clock offset')
    expect(agentEventSourceLabel('AgentCommand')).toBe('Command outcome')
    expect(agentEventSourceLabel('AgentLifecycle')).toBe('Agent Lifecycle')
    expect(agentEventSourceLabel('DiagnosticSnapshot')).toBe('Diagnostic Snapshot')
    expect(agentEventSourceLabel(null)).toBe('')
    expect(agentEventSourceLabel(' ')).toBe('')
  })
})

describe('the clock warning in the client PC views', () => {
  beforeEach(() => {
    vi.stubGlobal('$fetch', vi.fn(async () => []))
    vi.stubGlobal('useState', (_key: string, init?: () => any) => ref(init ? init() : undefined))
    vi.stubGlobal('useRuntimeConfig', () => ({ public: {} }))
  })
  afterEach(() => vi.unstubAllGlobals())

  const pc = (offset: number | null | undefined) => ({
    id: 'pc-1', name: 'IPC-1', hostname: 'ipc-1', macAddress: '02:00:00:00:00:01', lastOnline: new Date().toISOString(),
    telemetry: { isOnline: true }, controlledMachines: [], agentClockOffsetSeconds: offset
  }) as any

  it('the warning shows the offset and the hint, and nothing without a reading', () => {
    const banner = mount(AgentClockWarning, { props: { offsetSeconds: EIGHT_HOURS_AHEAD } })
    expect(banner.get('[data-testid="agent-clock-skew"]').attributes('role')).toBe('status')
    expect(banner.text()).toContain('Clock 7 h 59 min ahead')
    expect(banner.text()).toContain('until its clock is synchronised')
    const compact = mount(AgentClockWarning, { props: { offsetSeconds: 900, compact: true } })
    expect(compact.get('[data-testid="agent-clock-skew"]').attributes('title')).toMatch(/rejects signed commands/)
    expect(compact.text()).toContain('Clock 15 min 0 s behind')
    for (const offsetSeconds of [null, undefined, 120]) {
      expect(mount(AgentClockWarning, { props: { offsetSeconds } }).find('[data-testid="agent-clock-skew"]').exists()).toBe(false)
    }
  })

  it('the fleet card and table show it per PC, the client panel as a note', () => {
    expect(mount(ControllerCard, { props: { pc: pc(900) }, global: { stubs } }).text()).toContain('Clock 15 min 0 s behind')
    expect(mount(ControllerCard, { props: { pc: pc(null) }, global: { stubs } }).find('[data-testid="agent-clock-skew"]').exists()).toBe(false)

    const table = mount(ControllerTable, { props: { controllers: [pc(EIGHT_HOURS_AHEAD), { ...pc(10), id: 'pc-2', hostname: 'ipc-2' }, { ...pc(null), id: 'pc-3', hostname: 'ipc-3' }] }, global: { stubs } })
    const warnings = table.findAll('[data-testid="agent-clock-skew"]')
    expect(warnings).toHaveLength(1)
    expect(warnings[0]!.text()).toContain('Clock 7 h 59 min ahead')

    const panel = mount(ControllerTelemetryCard, { props: { controller: pc(-400) }, global: { stubs } })
    expect(panel.get('[data-testid="agent-clock-skew"]').text()).toMatch(/Clock 6 min 40 s ahead.*until its clock is synchronised/s)
  })
})

describe('useControllers keeps the offset the backend lists', () => {
  let answer: unknown[]
  beforeEach(() => {
    const states = new Map<string, any>()
    vi.stubGlobal('useState', (key: string, init?: () => unknown) => {
      if (!states.has(key)) states.set(key, ref(init ? init() : undefined))
      return states.get(key)
    })
    vi.stubGlobal('$fetch', vi.fn(async () => answer))
  })
  afterEach(() => vi.unstubAllGlobals())

  it('as a number, and null when the backend has none', async () => {
    const { useControllers } = await import('~/composables/useControllers')
    const { controllers, fetchControllers } = useControllers({ poll: false })
    answer = [
      { id: 'c-1', hostname: 'IPC-1', lastSeen: new Date().toISOString(), agentClockOffsetSeconds: EIGHT_HOURS_AHEAD },
      { id: 'c-2', hostname: 'IPC-2', lastSeen: new Date().toISOString(), agentClockOffsetSeconds: null },
      { id: 'c-3', hostname: 'IPC-3', lastSeen: new Date().toISOString() }
    ]
    await fetchControllers()
    await flushPromises()
    expect(controllers.value.map(c => c.agentClockOffsetSeconds)).toEqual([EIGHT_HOURS_AHEAD, null, null])
    // The backend restarted: the offset is unknown again, and the warning goes.
    answer = [{ ...(answer[0] as object), agentClockOffsetSeconds: null }]
    await fetchControllers(true)
    expect(controllers.value[0]!.agentClockOffsetSeconds).toBeNull()
  })
})
