import { describe, it, expect, vi } from 'vitest'
import { createLauncherEngine, providerAnswers, type LauncherEngineState } from '~/utils/launcher/launcherEngine'
import { createEntitySearchClient, readKindPage, entitySearchUrl } from '~/utils/launcher/entitySearch'
import { stationResult, ticketResult, controllerResult, inventoryResult, userResult, ticketNumberKeys, statusTone, type EntityResultEnv } from '~/utils/launcher/entityResults'
import { createEntityProvider, ENTITY_PROVIDER_DEFS, qrPayloadResult, searchPageRoute } from '~/utils/launcher/entityProviders'
import {
  createPagesProvider, createCommandsProvider, builtInCommands, createCalculatorProvider, createHelpProvider,
  pageContextResults, recentResult
} from '~/utils/launcher/localProviders'
import { createLuaActionsProvider } from '~/utils/launcher/luaActionsProvider'
import type { LauncherMatchContext, LauncherProvider, LauncherResult, LauncherRunContext } from '~/types/launcher'

const baseContext = (over: Partial<LauncherMatchContext> = {}): Omit<LauncherMatchContext, 'scoped'> => ({
  currentRoute: '/dashboard/overview',
  origin: 'https://heimdall.plant',
  userName: 'Anna Tech',
  isModuleEnabled: () => true,
  frecency: () => 0,
  recent: () => [],
  ...over
})

const env: EntityResultEnv = { currentPath: '/dashboard/overview', userName: 'Anna Tech', origin: 'https://heimdall.plant', ticketingEnabled: true, telemetryEnabled: true }

const local = (id: string, titles: string[], over: Partial<LauncherProvider> = {}): LauncherProvider => ({
  id,
  label: id,
  scope: 'pages',
  weight: 1,
  order: 1,
  match: () => titles.map(t => ({ id: `${id}:${t}`, providerId: id, kind: 'page', title: t, icon: 'i', score: 0, searchFields: [t], actions: [] })),
  ...over
})

function manualTimers() {
  const queue: Array<() => void> = []
  return {
    setTimer: (fn: () => void) => { queue.push(fn); return queue.length },
    clearTimer: () => { queue.length = 0 },
    flush: () => { const fns = queue.splice(0); fns.forEach(f => f()) }
  }
}

const flushPromises = () => new Promise(r => setTimeout(r, 0))

describe('launcher engine', () => {
  it('answers local providers synchronously and remote ones after the debounce, streaming', async () => {
    const timers = manualTimers()
    let resolveRemote!: (r: LauncherResult[]) => void
    const remote: LauncherProvider = {
      ...local('remote', []),
      scope: 'stations',
      remote: true,
      match: vi.fn(() => new Promise<LauncherResult[]>(r => { resolveRemote = r }))
    }
    const states: LauncherEngineState[] = []
    const engine = createLauncherEngine({
      providers: () => [local('pages', ['Plant map', 'Telemetry']), remote],
      context: () => baseContext(),
      onChange: s => states.push(s),
      ...timers
    })

    engine.setQuery({ raw: 'map', text: 'map', scope: null })
    const first = states.at(-1)!
    expect(first.groups.map(g => g.providerId)).toEqual(['pages'])
    expect(first.groups[0]!.results.map(r => r.title)).toEqual(['Plant map'])
    expect(first.pending).toBe(1)
    expect(remote.match).not.toHaveBeenCalled()

    timers.flush()
    expect(remote.match).toHaveBeenCalledTimes(1)
    resolveRemote([{ id: 'remote:1', providerId: 'remote', kind: 'station', title: 'Map station', icon: 'i', score: 0, baseScore: 0.9, searchFields: ['Map station'], actions: [] }])
    await flushPromises()
    const last = states.at(-1)!
    expect(last.pending).toBe(0)
    expect(last.groups.map(g => g.providerId).sort()).toEqual(['pages', 'remote'])
  })

  it('aborts the previous run and ignores its late answer', async () => {
    const timers = manualTimers()
    const signals: AbortSignal[] = []
    const resolvers: Array<(r: LauncherResult[]) => void> = []
    const remote: LauncherProvider = {
      ...local('remote', []),
      scope: 'stations',
      remote: true,
      match: (_q, signal) => { signals.push(signal); return new Promise<LauncherResult[]>(r => resolvers.push(r)) }
    }
    const states: LauncherEngineState[] = []
    const engine = createLauncherEngine({ providers: () => [remote], context: () => baseContext(), onChange: s => states.push(s), ...timers })
    engine.setQuery({ raw: 'op', text: 'op', scope: null })
    timers.flush()
    engine.setQuery({ raw: 'op3', text: 'op3', scope: null })
    expect(signals[0]!.aborted).toBe(true)
    timers.flush()
    resolvers[0]!([{ id: 'stale', providerId: 'remote', kind: 'station', title: 'OP20', icon: 'i', score: 0, baseScore: 1, searchFields: ['OP20'], actions: [] }])
    resolvers[1]!([{ id: 'fresh', providerId: 'remote', kind: 'station', title: 'OP30', icon: 'i', score: 0, baseScore: 1, searchFields: ['OP30'], actions: [] }])
    await flushPromises()
    expect(states.at(-1)!.groups[0]!.results.map(r => r.id)).toEqual(['fresh'])
  })

  it('keeps matching results of the previous query visible until the provider answers again', async () => {
    const timers = manualTimers()
    let calls = 0
    const remote: LauncherProvider = {
      ...local('remote', []),
      scope: 'stations',
      remote: true,
      match: () => {
        calls++
        return calls === 1
          ? Promise.resolve([
              { id: 'a', providerId: 'remote', kind: 'station', title: 'OP30 Welding', icon: 'i', score: 0, baseScore: 1, searchFields: ['OP30 Welding'], actions: [] },
              { id: 'b', providerId: 'remote', kind: 'station', title: 'OP31 Press', icon: 'i', score: 0, baseScore: 1, searchFields: ['OP31 Press'], actions: [] }
            ])
          : new Promise<LauncherResult[]>(() => {})
      }
    }
    const states: LauncherEngineState[] = []
    const engine = createLauncherEngine({ providers: () => [remote], context: () => baseContext(), onChange: s => states.push(s), ...timers })
    engine.setQuery({ raw: 'op3', text: 'op3', scope: null })
    timers.flush()
    await flushPromises()
    engine.setQuery({ raw: 'op30', text: 'op30', scope: null })
    expect(states.at(-1)!.groups[0]!.results.map(r => r.id)).toEqual(['a'])
    expect(states.at(-1)!.pending).toBe(1)
  })

  it('shows empty states for the empty launcher and reports failing providers', async () => {
    const timers = manualTimers()
    const broken: LauncherProvider = { ...local('broken', []), scope: 'stations', remote: true, match: () => Promise.reject(new Error('down')) }
    const recent: LauncherProvider = { ...local('recent', []), scope: undefined, scopedOnly: true, emptyState: () => [{ id: 'r', providerId: 'recent', kind: 'page', title: 'Recent thing', icon: 'i', score: 0, searchFields: [], actions: [] }] }
    const states: LauncherEngineState[] = []
    const engine = createLauncherEngine({ providers: () => [broken, recent], context: () => baseContext(), onChange: s => states.push(s), ...timers })
    engine.setQuery({ raw: '', text: '', scope: null })
    expect(states.at(-1)!.groups.map(g => g.providerId)).toEqual(['recent'])
    engine.setQuery({ raw: 'op', text: 'op', scope: null })
    timers.flush()
    await flushPromises()
    expect(states.at(-1)!.failed).toEqual(['broken'])
  })

  it('asks only the scope\'s providers when scoped', () => {
    const pages = local('pages', ['a'])
    const tickets = { ...local('tickets', ['b']), scope: 'tickets' as const }
    const help = { ...local('help', ['c']), scope: 'help' as const, scopedOnly: true }
    expect(providerAnswers(tickets, { raw: '', text: '', scope: 'tickets' })).toBe(true)
    expect(providerAnswers(pages, { raw: '', text: '', scope: 'tickets' })).toBe(false)
    expect(providerAnswers(help, { raw: 'x', text: 'x', scope: null })).toBe(false)
    expect(providerAnswers({ ...pages, minQueryLength: 2 }, { raw: 'x', text: 'x', scope: null })).toBe(false)
  })
})

describe('entity search client', () => {
  it('coalesces the kinds asked in one tick into a single request', async () => {
    const fetcher = vi.fn(async (_url: string) => ({ kinds: ['stations', 'tickets'], stations: [{ id: 's1' }], tickets: [{ id: 't1' }, { id: 't2' }] }))
    const client = createEntitySearchClient(fetcher)
    const signal = new AbortController().signal
    const [stations, tickets] = await Promise.all([
      client.search('op30', 'stations', { limit: 2, signal }),
      client.search('op30', 'tickets', { limit: 2, signal })
    ])
    expect(fetcher).toHaveBeenCalledTimes(1)
    expect(fetcher.mock.calls[0]![0]).toBe('/api/v1/search?q=op30&kinds=stations%2Ctickets&limit=2')
    expect(stations).toEqual({ rows: [{ id: 's1' }], offset: 0, hasMore: false })
    expect(tickets.hasMore).toBe(true)
  })

  it('reads per-kind paging when the backend sends it, and rejects non-search responses', () => {
    expect(readKindPage({ kinds: ['tickets'], tickets: [{}], paging: { tickets: { offset: 20, hasMore: false } } }, 'tickets', 1, 20))
      .toEqual({ rows: [{}], offset: 20, hasMore: false })
    expect(() => readKindPage([], 'tickets', 5)).toThrow()
    expect(entitySearchUrl('x y', ['inventory'], 25, 50)).toBe('/api/v1/search?q=x+y&kinds=inventory&limit=25&offset=50')
  })

  it('rejects at once for an aborted signal', async () => {
    const controller = new AbortController()
    controller.abort()
    const client = createEntitySearchClient(async () => ({ kinds: [] }))
    await expect(client.search('x', 'users', { limit: 1, signal: controller.signal })).rejects.toThrow()
  })
})

describe('entity results', () => {
  const runContext = (): LauncherRunContext & { calls: any[] } => {
    const calls: any[] = []
    return {
      calls,
      navigate: vi.fn(),
      copy: vi.fn(),
      notify: vi.fn((...a) => { calls.push(['notify', ...a]) }),
      request: vi.fn(async (...a) => { calls.push(['request', ...a]); return {} }) as any,
      setQuery: vi.fn(),
      pickEntity: vi.fn(),
      showQr: vi.fn(),
      close: vi.fn()
    }
  }

  it('maps a station hit with the context menu actions, preview and exact keys', () => {
    const r = stationResult({
      id: '11111111-1111-1111-1111-111111111111', name: 'L01-OP030', displayName: 'Welding', customIdentifier: 'OP030',
      pinnedObjectHandle: '2A4', machineType: 'Welder', groupId: 'L01', operationalState: 'Running', openTicketCount: 2,
      controllerId: '22222222-2222-2222-2222-222222222222', controllerHostname: 'IPC-L01-01', score: 0.9
    }, env)!
    expect(r.frecencyKey).toBe('station:11111111-1111-1111-1111-111111111111')
    expect(r.actions[0]).toMatchObject({ id: 'open', route: '/dashboard/machines/11111111-1111-1111-1111-111111111111' })
    // Shift+Enter: live telemetry of the station.
    expect(r.actions[1]).toMatchObject({ id: 'telemetry', route: '/dashboard/telemetry?station=11111111-1111-1111-1111-111111111111' })
    const ids = r.actions.map(a => a.id)
    expect(ids).toEqual(expect.arrayContaining(['map', 'create-ticket', 'controller', 'copy-id', 'copy-link', 'show-qr']))
    expect(ids).not.toContain('new-tab')
    expect(ids.at(-1)).toBe('decommission')
    expect(r.actions.find(a => a.id === 'copy-id')!.copy).toBe('2A4')
    expect(r.exactKeys).toEqual(['L01-OP030', 'OP030', '2A4'])
    expect(r.preview!.fields.find(f => f.label === 'Open tickets')).toMatchObject({ value: '2', tone: 'warn' })
    expect(Object.isFrozen(r)).toBe(true)
  })

  it('labels enum values and shows a line it cannot name as a short id', () => {
    const r = stationResult({
      id: 'a1', name: 'NV-L1-OP010', machineType: 'CncMachining', groupId: 'de30de30-f172-539a-9a0b-6f1c2d3e4f50', operationalState: 'InProgress'
    }, env)!
    expect(r.subtitle).toBe('CNC machining · Line id de30de30…')
    expect(r.badge).toBe('In progress')
    expect(r.preview!.fields.find(f => f.label === 'Type')!.value).toBe('CNC machining')
    expect(r.preview!.fields.find(f => f.label === 'Line id')!.value).toBe('de30de30…')
  })

  it('shows the line by name when the search names the station\'s machine group', () => {
    const r = stationResult({
      id: 'a1', name: 'NV-L1-OP010', machineType: 'CncMachining', groupId: 'de30de30-f172-539a-9a0b-6f1c2d3e4f50', groupName: 'Body shop line 7'
    }, env)!
    expect(r.subtitle).toBe('CNC machining · Line Body shop line 7')
    expect(r.preview!.fields.find(f => f.label === 'Line')!.value).toBe('Body shop line 7')
    expect(r.preview!.fields.find(f => f.label === 'Line id')).toBeUndefined()
    expect(r.searchFields).toContain('Body shop line 7')
  })

  it('tolerates hits of an older backend without the preview fields', () => {
    const r = stationResult({ id: 'a1', name: 'OP10' }, env)!
    expect(r.actions[0]!.route).toContain('/dashboard/machines')
    expect(stationResult({ name: 'no id' }, env)).toBeNull()
  })

  it('maps tickets with number keys and "Assign to me"', async () => {
    expect(ticketNumberKeys('TKT-000042')).toEqual(['TKT-000042', '000042', '42'])
    const r = ticketResult({ id: 't1', ticketNumber: 'TKT-000042', title: 'Gripper fault', status: 'Open', stationName: 'OP30', stationId: 'm1', isLineStop: true }, env)!
    expect(r.actions[0]).toMatchObject({ id: 'open', route: '/dashboard/tickets/t1' })
    expect(r.actions[1]).toMatchObject({ id: 'machine' })
    expect(r.badgeTone).toBe('bad')
    const assign = r.actions.find(a => a.id === 'assign-to-me')!
    const ctx = runContext()
    await assign.run!(ctx)
    expect(ctx.calls[0]).toEqual(['request', '/api/tickets/t1/reserve', { method: 'POST', body: { technician: 'Anna Tech' } }])
    // Closed tickets and own tickets do not offer it.
    expect(ticketResult({ id: 't2', title: 'x', status: 'Closed' }, env)!.actions.some(a => a.id === 'assign-to-me')).toBe(false)
    expect(ticketResult({ id: 't3', title: 'x', status: 'Open', assignedTechnicianName: 'anna tech' }, env)!.actions.some(a => a.id === 'assign-to-me')).toBe(false)
  })

  it('maps controllers, people and inventory', () => {
    const now = Date.parse('2026-11-13T10:00:00Z')
    const c = controllerResult({ id: 'c1', hostname: 'IPC-1', ipAddress: '10.0.0.5', lastOnline: '2026-11-13T09:58:00Z' }, env, now)!
    expect(c.badge).toBe('Online')
    expect(c.actions[0]!.route).toBe('/dashboard/clients/c1')
    expect(c.exactKeys).toContain('10.0.0.5')
    const u = userResult({ id: 'u1', name: 'Anna', email: 'anna@x', role: 'technician' }, env)!
    expect(u.actions[0]!.route).toBe('/dashboard/users/u1')
    expect(u.actions.find(a => a.id === 'copy-email')!.copy).toBe('anna@x')
    const i = inventoryResult({ id: 'i1', name: 'Bearing', isStockItem: true, stockQuantity: 2, minStockThreshold: 5, machineId: 'm1', machineName: 'OP30' }, env)!
    expect(i.badgeTone).toBe('warn')
    expect(i.actions[1]).toMatchObject({ id: 'machine' })
    expect(statusTone('Fault')).toBe('bad')
    expect(statusTone('Running')).toBe('ok')
  })

  it('leaves out ticket and telemetry actions when those modules are off', () => {
    const r = stationResult({ id: 'm1', name: 'OP10', pinnedObjectHandle: 'H1' }, { ...env, ticketingEnabled: false, telemetryEnabled: false })!
    expect(r.actions.map(a => a.id)).not.toEqual(expect.arrayContaining(['create-ticket']))
    expect(r.actions.map(a => a.id)).not.toContain('telemetry')
  })
})

describe('entity providers', () => {
  const ticketsDef = ENTITY_PROVIDER_DEFS.find(d => d.kind === 'tickets')!

  it('search their kind remotely and show recents for a short scoped query', async () => {
    const client = { search: vi.fn(async () => ({ rows: [{ id: 't1', title: 'Fault', ticketNumber: 'TKT-1' }], offset: 0, hasMore: false })), reset: vi.fn() }
    const provider = createEntityProvider(ticketsDef, client)
    const signal = new AbortController().signal
    const results = await provider.match({ raw: 'fault', text: 'fault', scope: null }, signal, { ...baseContext(), scoped: false })
    expect(client.search).toHaveBeenCalledWith('fault', 'tickets', { limit: 5, signal })
    expect((results as LauncherResult[])[0]!.title).toBe('Fault')
    const recentTicket = { id: 'recent:ticket:1', providerId: 'recent', kind: 'ticket', title: 'r', icon: 'i', score: 0, searchFields: [], actions: [] } as LauncherResult
    const recents = provider.match({ raw: '', text: '', scope: 'tickets' }, signal, { ...baseContext({ recent: k => (k === 'ticket' ? [recentTicket] : []) }), scoped: true })
    expect(recents).toEqual([recentTicket])
    expect(provider.showAllRoute!({ raw: 'fault', text: 'fault', scope: null })).toBe(searchPageRoute('fault', 'tickets'))
  })

  it('stay silent when their module is off', () => {
    const client = { search: vi.fn(), reset: vi.fn() }
    const provider = createEntityProvider(ticketsDef, client as any)
    expect(provider.match({ raw: 'x1', text: 'x1', scope: null }, new AbortController().signal, { ...baseContext({ isModuleEnabled: () => false }), scoped: false })).toEqual([])
    expect(client.search).not.toHaveBeenCalled()
  })

  it('open scanned QR payloads', () => {
    expect(qrPayloadResult('heimdall://action?action=view-ticket&ticketId=abc')!.actions[0]!.route).toBe('/dashboard/tickets/abc')
    expect(qrPayloadResult('https://h.plant/mobile/action?action=report-incident&stationId=OP30')!.actions[0]!.route)
      .toBe('/mobile/action?action=report-incident&stationId=OP30')
    expect(qrPayloadResult('OP30')).toBeNull()
  })
})

describe('local providers', () => {
  const ctx = (over: Partial<LauncherMatchContext> = {}) => ({ ...baseContext(over), scoped: false })
  const signal = new AbortController().signal

  it('pages and commands offer their entries, commands respect availability', () => {
    const pages = createPagesProvider(() => [{ title: 'Plant Map', route: '/dashboard/map', section: 'Management' }])
    expect((pages.match({ raw: '', text: '', scope: 'pages' }, signal, ctx()) as LauncherResult[])[0]).toMatchObject({ frecencyKey: 'page:/dashboard/map' })
    const commands = createCommandsProvider(() => builtInCommands({ toggleTheme: vi.fn(), signOut: vi.fn(), userName: () => 'Anna' }))
    const all = commands.match({ raw: '', text: '', scope: 'commands' }, signal, ctx()) as LauncherResult[]
    expect(all.map(r => r.id)).toEqual(expect.arrayContaining(['commands:create-ticket', 'commands:toggle-theme', 'commands:sign-out', 'commands:line-stop']))
    const noTicketing = commands.match({ raw: '', text: '', scope: 'commands' }, signal, ctx({ isModuleEnabled: m => m !== 'ticketing' })) as LauncherResult[]
    expect(noTicketing.map(r => r.id)).not.toContain('commands:create-ticket')
    expect(commands.emptyState!(ctx()).every(r => r.kind === 'command')).toBe(true)
    expect(all.find(r => r.id === 'commands:line-stop')!.actions[0]!.route).toBe('/dashboard/tickets/new?lineStop=1')
  })

  it('a pick-a-station command asks for its argument', () => {
    const commands = createCommandsProvider(() => builtInCommands({ toggleTheme: vi.fn(), signOut: vi.fn(), userName: () => undefined }))
    const telemetry = (commands.match({ raw: '', text: '', scope: 'commands' }, signal, ctx()) as LauncherResult[]).find(r => r.id === 'commands:station-telemetry')!
    const run = { pickEntity: vi.fn() } as unknown as LauncherRunContext
    telemetry.actions[0]!.run!(run)
    expect(run.pickEntity).toHaveBeenCalledWith('stations', 'telemetry', 'Telemetry for')
  })

  it('the calculator answers arithmetic globally and anything when scoped', () => {
    const calc = createCalculatorProvider()
    expect(calc.match({ raw: '12*4', text: '12*4', scope: null }, signal, ctx())).toMatchObject([{ title: '48', actions: [{ copy: '48' }, { copy: '48' }] }])
    expect(calc.match({ raw: 'op30', text: 'op30', scope: null }, signal, ctx())).toEqual([])
    expect(calc.match({ raw: '10 bar to psi', text: '10 bar to psi', scope: null }, signal, ctx())).toMatchObject([{ title: '145.0377377 psi' }])
    expect(calc.match({ raw: '42', text: '42', scope: 'calculator' }, signal, ctx())).toMatchObject([{ title: '42' }])
  })

  it('help lists every keyword with a completion and the shortcuts', () => {
    const rows = createHelpProvider().match({ raw: '', text: '', scope: 'help' }, signal, ctx()) as LauncherResult[]
    expect(rows.find(r => r.id === 'help:scope:tickets')!.completion).toBe('t ')
    expect(rows.find(r => r.id === 'help:scope:commands')!.completion).toBe('>')
    expect(rows.some(r => r.badge?.includes('Ctrl/Cmd+K'))).toBe(true)
  })

  it('suggests actions for the entity of the current page', () => {
    const station = pageContextResults({ ...ctx({ currentRoute: '/dashboard/machines?search=L01-OP030&tree=m1' }) })
    expect(station.map(r => r.title)).toEqual(['Open telemetry for L01-OP030', 'Create ticket for L01-OP030', 'Tickets of L01-OP030'])
    expect(station[0]!.actions[0]!.route).toBe('/dashboard/telemetry?station=m1')
    // The station's own page offers the same, plus a link to copy.
    const page = pageContextResults({ ...ctx({ currentRoute: '/dashboard/machines/m1?tab=hardware' }) })
    expect(page.map(r => r.title)).toEqual(['Copy link to this page', 'Open telemetry for this station', 'Create ticket for this station', 'Tickets of this station'])
    expect(page[0]!.actions[0]!.copy).toBe('https://heimdall.plant/dashboard/machines/m1')
    expect(page[1]!.actions[0]!.route).toBe('/dashboard/telemetry?station=m1')
    const controller = pageContextResults({ ...ctx({ currentRoute: '/dashboard/clients/c1' }) })
    expect(controller.map(r => r.title)).toEqual(['Copy link to this page', 'Open telemetry for this controller'])
    const ticket = pageContextResults({ ...ctx({ currentRoute: '/dashboard/tickets/t9' }) })
    expect(ticket.map(r => r.title)).toEqual(['Copy link to this ticket', 'Assign this ticket to me'])
    expect(ticket[0]!.actions[0]!.copy).toBe('https://heimdall.plant/dashboard/tickets/t9')
    expect(pageContextResults({ ...ctx({ currentRoute: '/dashboard/tickets/new' }) })).toEqual([])
  })

  it('recent rows open their route and can be forgotten', () => {
    const forget = vi.fn()
    const r = recentResult({ key: 'ticket:1', kind: 'ticket', title: 'Fault', route: '/dashboard/tickets/1', count: 1, lastUsed: 1 }, forget)!
    expect(r.actions[0]!.route).toBe('/dashboard/tickets/1')
    r.actions[1]!.run!({} as LauncherRunContext)
    expect(forget).toHaveBeenCalledWith('ticket:1')
    expect(recentResult({ key: 'command:x', kind: 'command', title: 'x', count: 1, lastUsed: 1 }, forget)).toBeNull()
  })

  it('Lua action buttons become commands, fetched once per TTL', async () => {
    const list = vi.fn(async () => [
      { id: 'l1', title: 'Restart OPC bridge', targetZone: 'DashboardOverview', extensionType: 'ActionButton', icon: 'i-lucide-refresh-cw' },
      { id: 'l2', title: 'A badge', targetZone: 'MachineDetails', extensionType: 'Badge', icon: 'x' }
    ] as any)
    const invoke = vi.fn(async () => ({ success: true, output: 'ok' }))
    let now = 0
    const provider = createLuaActionsProvider({ list, invoke }, () => now, 1000)
    const first = await provider.match({ raw: 'opc', text: 'opc', scope: null }, signal, ctx())
    await provider.match({ raw: 'opc', text: 'opc', scope: null }, signal, ctx())
    expect(list).toHaveBeenCalledTimes(1)
    expect(first.map(r => r.title)).toEqual(['Restart OPC bridge'])
    const notify = vi.fn()
    await first[0]!.actions[0]!.run!({ notify } as unknown as LauncherRunContext)
    expect(invoke).toHaveBeenCalledWith('l1')
    expect(notify).toHaveBeenCalledWith('Restart OPC bridge: ok')
    now = 2000
    await provider.match({ raw: 'opc', text: 'opc', scope: null }, signal, ctx())
    expect(list).toHaveBeenCalledTimes(2)
  })
})
