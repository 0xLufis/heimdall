import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import {
  COMMAND_FILTERS, commandActor, commandState, commandTypeLabel, historyPointNoun, historySamples, historyStart, retentionNote, retentionStart, seriesOf, sortCommands,
  windowMs, windowWasCut, withLiveReports
} from '~/utils/clientPcHistory'
import { pickChoice } from './helpers/choiceControls'

/**
 * Client PC page: stored resource history with a window selector (GET /api/v1/ClientPc/{id}/metrics),
 * live reports appended, and the agent command list in the Commands tab (GET /api/v1/AgentCommand/{id}),
 * with the live-only behaviour kept when a route answers 404.
 */
const probe = (name: string, props: string[] = []) => ({
  default: defineComponent({ name, props, setup: (p: any) => () => h('div', { [`data-${name.toLowerCase()}`]: '', 'data-points': Array.isArray(p.points) ? p.points.length : undefined }) })
})
vi.mock('~/components/charts/TimeSeriesChart.vue', () => probe('Chart', ['points', 'label', 'from', 'to', 'resolutionMs']))
vi.mock('~/components/controllers/AgentLifecycleTimeline.vue', () => probe('LifecycleTimeline', ['entries']))
vi.mock('~/components/controllers/PlcDriverHealthPanel.vue', () => probe('PlcDrivers', ['systemMetadata']))
vi.mock('~/components/controllers/ControllerCommandModal.vue', () => probe('CommandModal', ['controller', 'open']))
vi.mock('~/components/controllers/RemoteQuickViewModal.vue', () => probe('RemoteModal', ['controller', 'open']))
vi.mock('~/components/diagnostics/AgentCrashReportsPanel.vue', () => probe('CrashReports', ['clientPcId']))
vi.mock('~/components/dashboard/MapPinningDialog.vue', () => probe('PinDialog', ['open']))
const authSession = vi.hoisted(() => ({ current: null as null | Record<string, { value: unknown }> }))
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  const { ref: vueRef } = await import('vue')
  const session = {
    user: vueRef({ id: 'u-admin', name: 'Admin' }), userRole: vueRef('system_admin'), dedicationTier: vueRef('manager'), simulatedPersona: vueRef(null),
    canManageEndpoints: vueRef(true), canExecuteRemote: vueRef(true), isAdmin: vueRef(true), isSystemAdmin: vueRef(true), canAdministerSystem: vueRef(true)
  }
  authSession.current = session
  return { ...actual, useAuthSession: () => session }
})
vi.mock('~/services/maintenance', () => ({ getMaintenanceService: () => ({ subscribeToEvents: () => () => {} }) }))

const CTRL = 'd6e62c91-5a97-52fe-b4b5-58d5aebb52d7'
const NOW = Date.now()
const minute = (ago: number) => new Date(Math.floor(NOW / 60_000) * 60_000 - ago * 60_000).toISOString()
const point = (ago: number, cpu: number | null, mem: number | null = 50) => ({ t: minute(ago), cpuPercent: cpu, memoryPercent: mem, diskFreeBytes: 1e10, samples: 6 })

describe('client PC history helpers', () => {
  it('places history points in time and keeps missing values as gaps', () => {
    const samples = historySamples([point(1, 12), point(3, null, 40), { ...point(2, 9), t: 'x' }])
    expect(samples.map(s => [s.cpu, s.ram])).toEqual([[null, 40], [12, 50]])
    expect(seriesOf(samples, 'cpu')).toHaveLength(1)
    expect(seriesOf(samples, 'ram')).toHaveLength(2)
    expect(historySamples(null)).toEqual([])
  })

  it('appends only the live reports that are newer than the history and inside the window', () => {
    const history = historySamples([point(5, 10), point(4, 11)])
    const last = history[1]!.t
    const live = [{ t: last - 1000, cpu: 99, ram: 99 }, { t: last + 30_000, cpu: 13, ram: 51 }, { t: last + 60_000, cpu: 14, ram: 52 }]
    expect(withLiveReports(history, live).map(s => s.cpu)).toEqual([10, 11, 13, 14])
    expect(withLiveReports([], live, last)).toHaveLength(2)
    expect(withLiveReports([], live)).toHaveLength(3)
  })

  it('reads the point spacing from resolutionSeconds and notices a cut window', () => {
    expect(historyPointNoun(60)).toBe('per-minute averages')
    expect(historyPointNoun(300)).toBe('5-minute means')
    expect(historyPointNoun(3600)).toBe('hourly means')
    expect(historyPointNoun(21600)).toBe('6-hour means')
    expect(historyPointNoun(86400)).toBe('daily means')
    expect(windowMs('24h')).toBe(86_400_000)
    const from = Date.UTC(2026, 0, 1)
    expect(windowWasCut(from, { from: new Date(from).toISOString(), resolutionSeconds: 300 })).toBe(false)
    expect(windowWasCut(from, { from: new Date(from + 200_000).toISOString(), resolutionSeconds: 300 })).toBe(false)
    expect(windowWasCut(from, { from: new Date(from + 30 * 86_400_000).toISOString(), resolutionSeconds: 86400 })).toBe(true)
  })

  it('knows the retention the backend reports and starts the history there (review ui-16)', () => {
    const to = Date.UTC(2026, 10, 17, 12)
    const from = to - 7 * 86_400_000
    const iso = (t: number) => new Date(t).toISOString()
    // A newer backend: retentionDays, and `from` clamped to it.
    const clamped = { from: iso(to - 3 * 86_400_000), to: iso(to), resolutionSeconds: 3600, retentionDays: 3 }
    expect(retentionStart(clamped)).toBe(to - 3 * 86_400_000)
    expect(historyStart(from, clamped)).toBe(to - 3 * 86_400_000)
    expect(windowWasCut(from, clamped)).toBe(true)
    expect(retentionNote(from, clamped, s => s)).toBe(`Reports older than 3 days are not kept: the history starts ${iso(to - 3 * 86_400_000)}.`)
    // retentionDays without a clamped `from` still starts the history at the retention.
    const unclamped = { ...clamped, from: iso(from) }
    expect(historyStart(from, unclamped)).toBe(to - 3 * 86_400_000)
    expect(retentionNote(from, { ...unclamped, retentionDays: 1 }, s => s)).toMatch(/^Reports older than 1 day are not kept/)
    // A window inside the retention is not cut.
    expect(windowWasCut(to - 86_400_000, clamped)).toBe(false)
    expect(retentionNote(to - 86_400_000, clamped, s => s)).toBe('')
    // An older backend (no retentionDays): only a cut `from` tells, worded as before.
    const old = { from: iso(from), to: iso(to), resolutionSeconds: 3600 }
    expect(retentionStart(old)).toBeNull()
    expect(windowWasCut(from, old)).toBe(false)
    expect(retentionNote(from, { ...old, from: iso(from + 86_400_000) }, s => s)).toBe(`The history starts ${iso(from + 86_400_000)}: older reports are not kept.`)
    for (const bad of [0, -1, null, undefined, Number.NaN]) expect(retentionStart({ to: iso(to), retentionDays: bad as any })).toBeNull()
  })

  it('words command states as the backend lists them: queued, delivered, the agent\'s outcome, expired (follow-up plugin-push-failed)', () => {
    expect(COMMAND_FILTERS.map(f => f.value)).toEqual(['all', 'queued', 'delivered', 'completed', 'failed'])
    expect(commandState({ status: 'queued', result: null })).toEqual({ label: 'Queued', tone: 'info', detail: '' })
    expect(commandState({ status: 'delivered', result: null }).label).toBe('Delivered')
    expect(commandState({ status: 'failed', result: 'expired' })).toEqual({ label: 'Expired, not delivered', tone: 'bad', detail: '' })
    // Any other failed result is the agent's own reason, not an expiry.
    expect(commandState({ status: 'failed', result: 'rejected' }).label).toBe('Failed: rejected')
    expect(commandState({ status: 'failed', result: '' })).toEqual({ label: 'Failed', tone: 'bad', detail: '' })
    expect(commandState({ status: 'failed', result: null }).label).toBe('Failed')
    expect(commandState({ status: 'completed', result: ' Configuration updated ' })).toEqual({ label: 'Completed', tone: 'ok', detail: 'Configuration updated' })
    expect(commandState({ status: 'completed', result: null }).detail).toBe('')
    expect(commandActor({ createdBy: null })).toBe('system')
    expect(commandActor({ createdBy: 'Eva' })).toBe('Eva')
    expect(commandTypeLabel('UPDATE_CONFIG')).toBe('Update config')
    const sorted = sortCommands([
      { status: 'delivered', createdAt: '2026-11-16T10:00:00Z' }, { status: 'queued', createdAt: '2026-11-16T08:00:00Z' },
      { status: 'failed', createdAt: '2026-11-16T11:00:00Z' }, { status: 'queued', createdAt: '2026-11-16T09:00:00Z' }
    ])
    expect(sorted.map(c => `${c.status} ${c.createdAt.slice(11, 13)}`)).toEqual(['queued 09', 'queued 08', 'failed 11', 'delivered 10'])
  })
})

describe('client PC page: history and commands', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  let metricsAnswer: (query: Record<string, string>) => Promise<any>
  let commandsAnswer: (query: Record<string, string>) => Promise<any>
  let eventsAnswer: () => Promise<any>
  let controller: Record<string, any>

  const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (_p, { slots }) => () => h('a', slots.default?.()) })
  const stubs = { NuxtLink, ClientOnly: { template: '<div><slot /></div>' }, Icon: true }
  const page = async (start = `/dashboard/clients/${CTRL}`) => {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dashboard/clients/:id', component: { render: () => null } }, { path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push(start)
    await router.isReady()
    const wrapper = mount((await import('~/pages/dashboard/clients/[id].vue')).default, { global: { plugins: [router], stubs } })
    await flushPromises()
    return wrapper
  }
  const metricsCalls = () => fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/metrics'))
  const commandCalls = () => fetchMock.mock.calls.filter(([url]) => String(url).includes('/api/v1/AgentCommand/'))
  const notFound = () => Promise.reject({ statusCode: 404, data: { message: 'Not found' } })

  beforeEach(() => {
    const states = new Map<string, any>()
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('useState', (key: string, init?: () => any) => {
      if (!states.has(key)) states.set(key, ref(init ? init() : undefined))
      return states.get(key)
    })
    vi.stubGlobal('useHead', vi.fn())
    vi.stubGlobal('useRuntimeConfig', () => ({ public: {} }))
    controller = {
      id: CTRL, hostname: 'IPC-L01-MAIN', name: 'IPC-L01-MAIN', macAddress: '02:65:54:01:65:02', lastOnline: new Date(NOW).toISOString(), machines: [], responsibleTeams: [], inventoryItems: [],
      systemMetadata: {}, resourceAverages: { cpuUsageAverage: 41.3, ramUsageAverage: 55.1 }
    }
    metricsAnswer = () => Promise.resolve({ controllerId: CTRL, from: minute(60), to: minute(0), resolutionSeconds: 60, points: [point(30, 10), point(29, 11), point(10, 12), point(9, null, 48)] })
    commandsAnswer = () => Promise.resolve({ items: [
      { id: 'c1', type: 'UPDATE_CONFIG', status: 'delivered', createdAt: '2026-11-16T08:00:00Z', createdBy: 'Eva Engineer', deliveredAt: '2026-11-16T08:00:20Z', completedAt: null, result: null, summary: 'Update 3 configuration values' },
      { id: 'c2', type: 'FILE_CHECK', status: 'queued', createdAt: '2026-11-16T07:00:00Z', createdBy: null, deliveredAt: null, completedAt: null, result: null, summary: 'Check file C:\\\\TwinCAT\\\\boot.tmc' },
      { id: 'c3', type: 'PLUGIN_CONTROL', status: 'failed', createdAt: '2026-11-15T07:00:00Z', createdBy: 'Eva Engineer', deliveredAt: null, completedAt: null, result: 'expired', summary: 'Restart plugin kiosk-browser' },
      { id: 'c4', type: 'UPDATE_CONFIG', status: 'delivered', createdAt: '2026-10-01T07:00:00Z', createdBy: 'Eva Engineer', deliveredAt: null, completedAt: null, result: null, summary: 'Update 1 configuration value' },
      // Outcomes the agent reported (sweep-06): the result is the agent's message or reason.
      { id: 'c5', type: 'UPDATE_CONFIG', status: 'completed', createdAt: '2026-11-14T07:00:00Z', createdBy: 'Eva Engineer', deliveredAt: '2026-11-14T07:00:10Z', completedAt: null, result: 'Configuration updated: 2 values', summary: 'Update 2 configuration values' },
      { id: 'c6', type: 'PLUGIN_CONTROL', status: 'failed', createdAt: '2026-11-13T07:00:00Z', createdBy: 'Eva Engineer', deliveredAt: '2026-11-13T07:00:05Z', completedAt: null, result: 'Signature verification failed: issued in the future', summary: 'Restart plugin kiosk-browser' }
    ] })
    eventsAnswer = () => Promise.resolve([{ id: 'e-1', source: 'AgentLifecycle', level: 'Info', message: 'Agent started', timestamp: '2026-11-16T05:09:39Z' }])
    fetchMock = vi.fn((url: string, options?: any) => {
      if (url === '/api/v1/ClientPc') return Promise.resolve([controller])
      if (String(url).endsWith('/metrics')) return metricsAnswer(options?.query ?? {})
      if (String(url).includes('/api/v1/AgentCommand/')) return commandsAnswer(options?.query ?? {})
      if (String(url).includes('/agent-events')) return eventsAnswer()
      return Promise.resolve([])
    })
    vi.stubGlobal('$fetch', fetchMock)
  })

  it('charts the stored history of the chosen window, followed by the live report', { timeout: 30000 }, async () => {
    const wrapper = await page()
    const [url, options] = metricsCalls()[0]!
    expect(url).toBe(`/api/v1/ClientPc/${CTRL}/metrics`)
    expect(options.query.resolution).toBe('auto')
    expect(Date.parse(options.query.to) - Date.parse(options.query.from)).toBe(3_600_000)

    // 4 history minutes (one without a CPU value) + the live report of this page.
    const charts = wrapper.findAllComponents({ name: 'Chart' })
    expect(charts.map(c => c.props('label'))).toEqual(['CPU load', 'Memory in use'])
    expect(charts[0]!.props('points')).toHaveLength(4)
    expect(charts[1]!.props('points')).toHaveLength(5)
    expect(charts[0]!.props('points').at(-1)).toMatchObject({ value: 41.3 })
    // The chart covers the window and knows the spacing, so the missing minutes are drawn as gaps.
    expect(charts[0]!.props('resolutionMs')).toBe(60_000)
    expect(charts[0]!.props('to') - charts[0]!.props('from')).toBeGreaterThanOrEqual(3_600_000 - 1000)
    expect(wrapper.get('[data-testid="controller-resources"]').text()).toMatch(/Stored per-minute averages of the agent's reports.*Minutes without a report are gaps\./)
  })

  it('the window selector refetches; bucketed windows say what a point is', async () => {
    const wrapper = await page()
    metricsAnswer = () => Promise.resolve({ controllerId: CTRL, from: minute(1440), to: minute(0), resolutionSeconds: 300, points: [point(600, 20), point(595, 21), point(590, 22)] })
    await pickChoice(wrapper, '[data-testid="controller-history-window"]', '24 h')
    const last = metricsCalls().at(-1)![1]
    expect(Date.parse(last.query.to) - Date.parse(last.query.from)).toBe(86_400_000)
    expect(wrapper.get('[data-testid="controller-resources"]').text()).toContain('Stored 5-minute means')
    expect(wrapper.findAllComponents({ name: 'Chart' })[0]!.props('resolutionMs')).toBe(300_000)
    expect(wrapper.get('[data-testid="controller-history-window"]').findAll('button').map(b => b.text())).toEqual(['1 h', '8 h', '24 h', '7 d'])
  })

  it('says when the server cut the window', async () => {
    metricsAnswer = () => Promise.resolve({ controllerId: CTRL, from: minute(20), to: minute(0), resolutionSeconds: 60, points: [point(15, 20), point(14, 21)] })
    const wrapper = await page()
    expect(wrapper.get('[data-testid="controller-resources"]').text()).toMatch(/The history starts .*older reports are not kept\./)
  })

  it('a window longer than the retention says older reports are not kept, and draws no gap for them (review ui-16)', async () => {
    const wrapper = await page()
    const DAY = 86_400_000
    metricsAnswer = (query) => {
      const to = Date.parse(query.to)
      return Promise.resolve({ controllerId: CTRL, from: new Date(to - 3 * DAY).toISOString(), to: query.to, resolutionSeconds: 3600, retentionDays: 3, points: [point(60, 20), point(30, 21)] })
    }
    await pickChoice(wrapper, '[data-testid="controller-history-window"]', '7 d')
    const note = wrapper.get('[data-testid="controller-resources"]').text()
    expect(note).toMatch(/Reports older than 3 days are not kept: the history starts /)
    const requested = metricsCalls().at(-1)![1].query
    const chart = wrapper.findAllComponents({ name: 'Chart' })[0]!
    expect(chart.props('from')).toBe(Date.parse(requested.to) - 3 * DAY)
    expect(chart.props('from') - Date.parse(requested.from)).toBe(4 * DAY)
  })

  it('without retentionDays the window is drawn as requested, as before', async () => {
    const wrapper = await page()
    metricsAnswer = (query) => Promise.resolve({ controllerId: CTRL, from: query.from, to: query.to, resolutionSeconds: 3600, points: [point(60, 20), point(30, 21)] })
    await pickChoice(wrapper, '[data-testid="controller-history-window"]', '7 d')
    expect(wrapper.get('[data-testid="controller-resources"]').text()).not.toMatch(/not kept/)
    const requested = metricsCalls().at(-1)![1].query
    expect(wrapper.findAllComponents({ name: 'Chart' })[0]!.props('from')).toBe(Date.parse(requested.from))
  })

  it('404 from the metrics route keeps the live-only behaviour', async () => {
    metricsAnswer = notFound
    const wrapper = await page()
    expect(wrapper.find('[data-testid="controller-history-window"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="controller-resources"]').text()).toContain('the trends cover the reports received while this page is open')
    // One live report so far: no line yet.
    expect(wrapper.findAllComponents({ name: 'Chart' })).toHaveLength(0)
    expect(wrapper.findAll('[data-testid="controller-chart-empty"]')[0]!.text()).toBe('The trend starts with the next agent report.')
    expect(wrapper.get('[data-testid="controller-resources"]').text()).toContain('41.3')
  })

  it('an empty history window says so instead of drawing', async () => {
    controller.resourceAverages = {}
    metricsAnswer = () => Promise.resolve({ controllerId: CTRL, from: minute(60), to: minute(0), resolutionSeconds: 60, points: [] })
    const wrapper = await page()
    expect(wrapper.findAll('[data-testid="controller-chart-empty"]')[0]!.text()).toBe('No report was stored in this window.')
    expect(wrapper.find('[data-testid="controller-history-window"]').exists()).toBe(true)
  })

  it('the Commands tab lists the commands above the events, queued first', async () => {
    const wrapper = await page(`/dashboard/clients/${CTRL}?tab=commands`)
    expect(commandCalls()[0]![0]).toBe(`/api/v1/AgentCommand/${CTRL}`)
    expect(commandCalls()[0]![1].query).toEqual({ status: 'all', limit: 50 })
    const section = wrapper.get('[data-testid="controller-commands"]')
    const rows = section.findAll('tr[data-row-key]')
    expect(rows.map(r => r.attributes('data-row-key'))).toEqual(['c2', 'c1', 'c3', 'c5', 'c6', 'c4'])
    expect(rows[0]!.text()).toMatch(/Check file.*FILE_CHECK.*Queued.*by system/s)
    expect(rows[1]!.text()).toMatch(/Update 3 configuration values.*Delivered.*by Eva Engineer/s)
    expect(rows[2]!.text()).toContain('Expired, not delivered')
    // The agent's outcomes: completed with its message, failed with its reason (not "expired").
    expect(rows[3]!.text()).toMatch(/Completed.*Configuration updated: 2 values/s)
    expect(rows[4]!.text()).toContain('Failed: Signature verification failed: issued in the future')
    expect(rows[4]!.text()).not.toMatch(/Expired/)
    // Delivered before delivery times were recorded: the state without a time.
    expect(rows[5]!.text()).toMatch(/Delivered.*time not recorded/s)
    // Agents report outcomes, so the list filters by them too.
    expect(section.get('[data-testid="controller-command-filter"]').findAll('button').map(b => b.text())).toEqual(['All', 'Queued', 'Delivered', 'Completed', 'Failed'])
    expect(section.text()).not.toMatch(/does not confirm/)
    // The table sits above the stored events.
    const html = wrapper.html()
    expect(html.indexOf('data-testid="controller-commands"')).toBeLessThan(html.indexOf('Agent events'))
    expect(wrapper.text()).toContain('Agent started')
  })

  it('warns when the agent clock is beyond the command tolerance, and names clock and command events (follow-up agent-clock-ui)', async () => {
    controller.agentClockOffsetSeconds = -(7 * 3600 + 59 * 60)
    eventsAnswer = () => Promise.resolve([
      { id: 'e-3', source: 'AgentCommand', level: 'Warning', message: 'UPDATE_CONFIG rejected: the command expired at 2026-11-16T05:00:00Z', timestamp: '2026-11-16T05:11:00Z' },
      { id: 'e-2', source: 'AgentClock', level: 'Warning', message: "The agent's clock is 7 h 59 min ahead of the backend's (tolerance 5 min)", timestamp: '2026-11-16T05:10:00Z' }
    ])
    const wrapper = await page(`/dashboard/clients/${CTRL}?tab=commands`)
    expect(wrapper.get('[data-testid="agent-clock-skew"]').text()).toMatch(/Clock 7 h 59 min ahead.*rejects signed commands.*until its clock is synchronised/s)
    const text = wrapper.text()
    expect(text).toMatch(/Command outcome.*Clock offset/s)
    expect(text).not.toMatch(/Agent Clock|Agent Command/)
  })

  it('no clock warning without a reading or within the tolerance', async () => {
    controller.agentClockOffsetSeconds = null
    expect((await page()).find('[data-testid="agent-clock-skew"]').exists()).toBe(false)
    controller.agentClockOffsetSeconds = 12
    expect((await page()).find('[data-testid="agent-clock-skew"]').exists()).toBe(false)
  })

  it('the state filter asks the server', async () => {
    const wrapper = await page(`/dashboard/clients/${CTRL}?tab=commands`)
    commandsAnswer = () => Promise.resolve({ items: [] })
    await pickChoice(wrapper, '[data-testid="controller-command-filter"]', 'Queued')
    expect(commandCalls().at(-1)![1].query).toEqual({ status: 'queued', limit: 50 })
    expect(wrapper.get('[data-testid="controller-commands"]').text()).toContain('No queued command.')
  })

  it('Send command follows the backend on a client PC without an organisation: system administrators only (review r10)', async () => {
    controller.organizationId = null
    authSession.current!.canAdministerSystem!.value = false
    try {
      const wrapper = await page(`/dashboard/clients/${CTRL}?tab=commands`)
      expect(wrapper.get('[data-testid="controller-command"]').attributes('disabled')).toBeDefined()
      commandsAnswer = notFound
      const shared = await page(`/dashboard/clients/${CTRL}?tab=commands`)
      expect(shared.get('[data-testid="controller-commands-failed"]').text()).toMatch(/no organisation/)
    } finally {
      authSession.current!.canAdministerSystem!.value = true
    }
  })

  it('403 shows a no-access note, 404 an error message (no longer a silently missing section); the events stay', async () => {
    commandsAnswer = () => Promise.reject({ statusCode: 403, data: { message: 'Forbidden' } })
    const forbidden = await page(`/dashboard/clients/${CTRL}?tab=commands`)
    expect(forbidden.get('[data-testid="controller-commands-forbidden"]').text()).toMatch(/Your role cannot see this agent's commands/)
    expect(forbidden.find('[data-testid="controller-command-filter"]').exists()).toBe(false)
    expect(forbidden.text()).toContain('Agent started')

    commandsAnswer = notFound
    const missing = await page(`/dashboard/clients/${CTRL}?tab=commands`)
    expect(missing.find('[data-testid="controller-commands"]').exists()).toBe(true)
    expect(missing.get('[data-testid="controller-commands-failed"]').attributes('role')).toBe('alert')
    expect(missing.text()).toContain('Agent started')
  })
})
