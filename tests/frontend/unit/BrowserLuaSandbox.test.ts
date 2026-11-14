import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import { readFileSync, readdirSync, statSync } from 'node:fs'
import { join } from 'node:path'
import type { BrowserLuaLimits, BrowserLuaRuntime } from '@/utils/lua/browser/runtime'
import { runClientLua, sanitizeContext, createFormatters, clientScriptOf, CLIENT_LUA_LIMITS } from '@/utils/lua/browser/sandbox'
import { lintLua, parseLuaError, stripCommentsAndStrings } from '@/utils/lua/browser/lint'
import { loadBrowserLuaRuntime, setBrowserLuaRuntimeFactory, useBrowserLua } from '@/composables/useBrowserLua'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), success: vi.fn(), warning: vi.fn(), error: vi.fn() } }))
import DynamicUiExtensions from '@/components/lua/DynamicUiExtensions.vue'

type Script = (globals: Record<string, any>, limits: BrowserLuaLimits) => unknown

/** A fake engine: "code" names a JS function that plays the script against the globals the sandbox passes. */
function fakeRuntime(scripts: Record<string, Script>, syntax: Record<string, string> = {}) {
  const runs: Array<{ code: string; globals: Record<string, any>; limits: BrowserLuaLimits }> = []
  const runtime: BrowserLuaRuntime = {
    check: code => syntax[code] ?? null,
    run: async (code, globals, limits) => {
      runs.push({ code, globals, limits })
      const script = scripts[code]
      if (!script) throw new Error(`extension:1: attempt to call a nil value`)
      return script(globals, limits)
    }
  }
  return { runtime, runs }
}

describe('client Lua sandbox API', () => {
  it('passes only allow-listed, primitive context fields', () => {
    const ctx = sanitizeContext({
      route: { path: '/dashboard/stations/7', name: 'station', params: { id: '7' }, query: { tab: ['live', 'x'], nested: { a: 1 } as any } },
      zone: 'MachineDetails',
      station: { id: '7', name: 'ST-07', status: 'running', apiKey: 'secret', owner: { email: 'x@y' }, criticality: 3 },
      ticket: { id: 't1', title: 'Leak', priority: 'High', internalNotes: 'secret', assignee: { id: 'u' } }
    }, new Date('2026-11-14T10:00:00Z'))
    expect(ctx).toEqual({
      route: { path: '/dashboard/stations/7', name: 'station', params: { id: '7' }, query: { tab: 'live' } },
      zone: 'MachineDetails',
      now: '2026-11-14T10:00:00.000Z',
      station: { id: '7', name: 'ST-07', status: 'running', criticality: 3 },
      ticket: { id: 't1', title: 'Leak', priority: 'High' }
    })
  })

  it('exposes exactly ctx, ui (toast, badge), fmt and print, with bounded effects', async () => {
    const { runtime, runs } = fakeRuntime({
      script: (g) => {
        for (let i = 0; i < 10; i++) g.ui.toast(`t${i}`, i === 0 ? 'success' : 'nonsense')
        for (let i = 0; i < 20; i++) g.ui.badge(`b${i}`, i === 0 ? 'red' : 'javascript:alert(1)')
        g.print('a', 1, null, { x: 1 })
        return g.fmt.percent(12.345)
      }
    })
    const result = await runClientLua(runtime, 'script', { zone: 'TicketDetails' })
    expect(Object.keys(runs[0]!.globals).sort()).toEqual(['ctx', 'fmt', 'print', 'ui'])
    expect(Object.keys(runs[0]!.globals.ui).sort()).toEqual(['badge', 'toast'])
    expect(Object.keys(runs[0]!.globals.fmt).sort()).toEqual(['datetime', 'duration', 'number', 'percent', 'relative'])
    expect(runs[0]!.limits).toEqual({ timeoutMs: CLIENT_LUA_LIMITS.timeoutMs, memoryBytes: CLIENT_LUA_LIMITS.memoryBytes })
    expect(result.success).toBe(true)
    expect(result.returnValue).toBe('12.3%')
    expect(result.effects.toasts).toHaveLength(CLIENT_LUA_LIMITS.maxToasts)
    expect(result.effects.toasts[0]).toEqual({ message: 't0', level: 'success' })
    expect(result.effects.toasts[1]!.level).toBe('info')
    expect(result.effects.badges).toHaveLength(CLIENT_LUA_LIMITS.maxBadges)
    expect(result.effects.badges.map(b => b.color)).toEqual(['red', ...Array(CLIENT_LUA_LIMITS.maxBadges - 1).fill('blue')])
    expect(result.output).toEqual(['a\t1\tnil\t<table>'])
  })

  it('reports engine failures (syntax, runtime, limits) without throwing', async () => {
    const { runtime } = fakeRuntime({ slow: () => { throw new Error('Script exceeded its 250 ms time limit.') } })
    const result = await runClientLua(runtime, 'slow', {})
    expect(result).toMatchObject({ success: false, error: 'Script exceeded its 250 ms time limit.' })
    expect((await runClientLua(runtime, 'missing', {})).error).toMatch(/nil value/)
  })

  it('formats numbers, durations and times', () => {
    const fmt = createFormatters(() => new Date('2026-11-14T10:00:00Z'))
    expect(fmt.number(1234.567, 1)).toBe('1,234.6')
    expect(fmt.number('x')).toBe('')
    expect(fmt.duration(3725)).toBe('1h 2m')
    expect(fmt.duration(42)).toBe('42s')
    expect(fmt.datetime('2026-11-14T09:30:00Z')).toBe('2026-11-14 09:30')
    expect(fmt.relative('2026-11-14T09:58:00Z')).toBe('2 minutes ago')
    expect(fmt.relative('2026-11-15T10:00:00Z')).toBe('in 1 day')
  })

  it('finds an extension client script in its properties', () => {
    expect(clientScriptOf({ properties: { client_script: 'return 1' } })).toBe('return 1')
    expect(clientScriptOf({ properties: { clientScript: 'return 2' } })).toBe('return 2')
    expect(clientScriptOf({ properties: { client_script: '  ' } })).toBeNull()
    expect(clientScriptOf({})).toBeNull()
  })
})

describe('Lua lint', () => {
  it('parses Lua error positions', () => {
    expect(parseLuaError("script:4: 'end' expected near <eof>")).toEqual({ line: 4, message: "'end' expected near <eof>" })
    expect(parseLuaError('[string "x"]:2: unexpected symbol')).toEqual({ line: 2, message: 'unexpected symbol' })
    expect(parseLuaError('boom')).toEqual({ line: 1, message: 'boom' })
  })

  it('ignores comments and strings', () => {
    const stripped = stripCommentsAndStrings("local a = 'os.execute()' -- io.open()\n--[[ require('x') ]] local b = [[debug.x]]")
    expect(stripped).not.toMatch(/os\.|io\.|require|debug/)
    expect(stripped.split('\n')).toHaveLength(2)
    expect(lintLua("print('os.exit()') -- os.exit()")).toEqual([])
  })

  it('flags sandbox-blocked libraries, unknown API calls, globals and server-incompatible syntax', () => {
    const diagnostics = lintLua([
      'local f = io.open("x")', // 1
      'os.exit()', // 2
      'local ok = pcall(print)', // 3
      'machines.delete_all()', // 4
      'total = 1', // 5
      'local half = 7 // 2', // 6
      'local mask = 3 & 1', // 7
      'local x <const> = 1', // 8
      'local m = machines.get(context_machine_id)' // 9
    ].join('\n'), 'server')
    const at = (line: number) => diagnostics.filter(d => d.line === line).map(d => `${d.severity}: ${d.message}`)
    expect(at(1)).toEqual(["error: 'io' is not available in the sandbox."])
    expect(at(2)).toEqual(["error: 'os' is not available in the sandbox."])
    expect(at(3)).toEqual(["error: 'pcall' is not available in the sandbox."])
    expect(at(4)).toEqual(['warning: machines.delete_all is not part of the Lua API.'])
    expect(at(5)).toEqual(["info: 'total' is assigned without 'local' (a global for the rest of the run)."])
    expect(at(6)[0]).toMatch(/Integer division/)
    expect(at(7)[0]).toMatch(/Bitwise/)
    expect(at(8)[0]).toMatch(/<const>/)
    expect(at(9)).toEqual([])
  })

  it('checks browser scripts against the browser API', () => {
    const diagnostics = lintLua("ui.toast('hi')\nui.register_action({})\ntickets.create({})\nlocal s = fmt.percent(1)", 'browser')
    expect(diagnostics.map(d => [d.line, d.severity])).toEqual([[2, 'warning'], [3, 'error']])
  })
})

describe('useBrowserLua', () => {
  afterEach(() => setBrowserLuaRuntimeFactory(null))

  it('loads the runtime once, lazily, and checks syntax before linting', async () => {
    const { runtime } = fakeRuntime({}, { 'if x then': "script:1: 'end' expected near <eof>" })
    const factory = vi.fn(async () => runtime)
    setBrowserLuaRuntimeFactory(factory)
    expect(factory).not.toHaveBeenCalled()

    const lua = useBrowserLua()
    expect(await lua.diagnose('if x then')).toEqual([{ line: 1, message: "'end' expected near <eof>", severity: 'error', source: 'syntax' }])
    expect(await lua.diagnose('os.exit()')).toMatchObject([{ severity: 'error', source: 'lint' }])
    expect(await lua.diagnose('return 1')).toEqual([])
    await loadBrowserLuaRuntime()
    expect(factory).toHaveBeenCalledTimes(1)
    expect(lua.ready.value).toBe(true)
  })

  it('falls back to lint only when the runtime cannot load, and retries later', async () => {
    const factory = vi.fn(async () => { throw new Error('offline') })
    setBrowserLuaRuntimeFactory(factory)
    const lua = useBrowserLua()
    expect(await lua.diagnose('if x then')).toEqual([])
    expect(lua.loadError.value).toBe('offline')
    expect((await lua.runInBrowser('return 1', {})).error).toBe('offline')
    expect(factory).toHaveBeenCalledTimes(2)
  })

  it('keeps wasmoon out of the initial bundle: it is only ever imported dynamically', () => {
    const appDir = join(__dirname, '../../../src/frontend/web/app')
    const files: string[] = []
    const walk = (dir: string) => readdirSync(dir).forEach((name) => {
      const full = join(dir, name)
      if (statSync(full).isDirectory()) walk(full)
      else if (/\.(ts|vue)$/.test(name)) files.push(full)
    })
    walk(appDir)
    const sources = files.map(f => ({ file: f, source: readFileSync(f, 'utf8') }))
    // Only the runtime module touches wasmoon: the package by dynamic import, the binary as an asset URL.
    const importers = sources.filter(({ source }) => /['"]wasmoon/.test(source)).map(({ file }) => file)
    expect(importers.map(f => f.replace(/\\/g, '/').split('/app/')[1])).toEqual(['utils/lua/browser/wasmoonRuntime.ts'])
    const runtime = sources.find(({ file }) => file === importers[0])!.source
    expect(runtime).not.toMatch(/from\s+['"]wasmoon['"]/)
    expect(runtime).toMatch(/await import\('wasmoon'\)/)
    // ... and the runtime module itself is only ever imported dynamically.
    for (const { file, source } of sources) {
      if (file === importers[0]) continue
      expect(source, file).not.toMatch(/from\s+['"][^'"]*browser\/wasmoonRuntime['"]/)
    }
    expect(sources.some(({ source }) => /import\('~\/utils\/lua\/browser\/wasmoonRuntime'\)/.test(source))).toBe(true)
  })
})

describe('DynamicUiExtensions with browser scripts', () => {
  beforeEach(() => vi.clearAllMocks())
  afterEach(() => setBrowserLuaRuntimeFactory(null))

  it('runs client_script actions and badges in the browser and server handlers on the backend', async () => {
    const { runtime, runs } = fakeRuntime({
      summary: (g) => { g.ui.toast(`${g.ctx.station.name} ok`, 'success'); g.ui.badge('checked', 'green'); return 'Browser says hi' },
      hideBadge: () => false,
      labelBadge: (g) => `Status: ${g.ctx.station.status}`
    })
    setBrowserLuaRuntimeFactory(async () => runtime)
    const fetchMock = vi.fn((url: string) => {
      if (url.includes('/invoke')) return Promise.resolve({ success: true, returnValue: 'server ran', output: '' })
      return Promise.resolve([
        { id: 'client-action', title: 'Summary', targetZone: 'MachineDetails', extensionType: 'ActionButton', icon: 'i-lucide-x', properties: { client_script: 'summary' } },
        { id: 'server-action', title: 'Recalibrate', targetZone: 'MachineDetails', extensionType: 'ActionButton', icon: 'i-lucide-x', handlerFunctionName: 'server-action' },
        { id: 'hidden-badge', title: 'Hidden', targetZone: 'MachineDetails', extensionType: 'Badge', icon: 'i-lucide-x', properties: { client_script: 'hideBadge' } },
        { id: 'label-badge', title: 'Default', targetZone: 'MachineDetails', extensionType: 'Badge', icon: 'i-lucide-x', properties: { client_script: 'labelBadge' } },
        { id: 'plain-badge', title: 'Plain', targetZone: 'MachineDetails', extensionType: 'Badge', icon: 'i-lucide-x' }
      ])
    })
    ;(globalThis as any).$fetch = fetchMock

    const wrapper = mount(DynamicUiExtensions, {
      props: { zone: 'MachineDetails', context: { machine_id: 'm1' }, station: { id: 'm1', name: 'ST-01', status: 'running', token: 'secret' } }
    })
    await flushPromises()
    await flushPromises()

    const text = wrapper.text()
    expect(text).not.toContain('Hidden')
    expect(text).toContain('Status: running')
    expect(text).toContain('Plain')

    const buttons = wrapper.findAll('button')
    await buttons.find(b => b.text().includes('Summary'))!.trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.some(c => String(c[0]).includes('/invoke'))).toBe(false)
    const emitted = wrapper.emitted('actionInvoked')![0]![0] as { effects: { toasts: unknown[] } }
    expect(emitted.effects.toasts).toEqual([{ message: 'ST-01 ok', level: 'success' }])
    expect(wrapper.text()).toContain('Browser says hi')
    expect(wrapper.get('[data-testid="lua-client-badge"]').text()).toBe('checked')
    expect(runs.find(r => r.code === 'summary')!.globals.ctx.station).toEqual({ id: 'm1', name: 'ST-01', status: 'running' })

    await buttons.find(b => b.text().includes('Recalibrate'))!.trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.some(c => String(c[0]).includes('/ui-extensions/server-action/invoke'))).toBe(true)
    expect(wrapper.text()).toContain('server ran')
  })
})
