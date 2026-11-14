// @vitest-environment node
import { describe, it, expect, beforeAll } from 'vitest'
import { createWasmoonRuntime } from '@/utils/lua/browser/wasmoonRuntime'
import type { BrowserLuaRuntime } from '@/utils/lua/browser/runtime'
import { runClientLua } from '@/utils/lua/browser/sandbox'
import { parseLuaError } from '@/utils/lua/browser/lint'

/** The real wasmoon engine (Lua 5.4 in WebAssembly): compile checks, sandboxed globals and limits. */
describe('wasmoon browser Lua runtime', () => {
  let runtime: BrowserLuaRuntime

  beforeAll(async () => {
    runtime = await createWasmoonRuntime()
  })

  it('compiles without running and reports syntax errors with their line', () => {
    expect(runtime.check('local x = 1\nreturn x + 1')).toBeNull()
    const error = runtime.check('local x = 1\nif x then\n  print(x)\n')
    expect(error).toBeTruthy()
    expect(parseLuaError(error!)).toEqual({ line: 4, message: "'end' expected (to close 'if' at line 2) near <eof>" })
    // check() never executes: an endless loop compiles instantly.
    expect(runtime.check('while true do end')).toBeNull()
  })

  it('runs with only the safe libraries and the given globals', async () => {
    const value = await runtime.run(
      `return { os = type(os), io = type(io), load = type(load), require = type(require), debug = type(debug),
                coroutine = type(coroutine), string = type(string), math = type(math), n = add(2, 3), name = ctx.name }`,
      { add: (a: number, b: number) => a + b, ctx: { name: 'ST-01' } },
      { timeoutMs: 500, memoryBytes: 1024 * 1024 }
    )
    expect(value).toEqual({ os: 'nil', io: 'nil', load: 'nil', require: 'nil', debug: 'nil', coroutine: 'nil', string: 'table', math: 'table', n: 5, name: 'ST-01' })
  })

  it('stops endless loops at the time limit and memory bombs at the memory limit', async () => {
    const started = Date.now()
    await expect(runtime.run('while true do end', {}, { timeoutMs: 100, memoryBytes: 1024 * 1024 })).rejects.toThrow(/100 ms time limit/)
    expect(Date.now() - started).toBeLessThan(3000)
    await expect(runtime.run("local t = {} for i = 1, 1e7 do t[i] = string.rep('x', 64) .. i end", {}, { timeoutMs: 5000, memoryBytes: 256 * 1024 }))
      .rejects.toThrow(/memory limit/)
  })

  it('isolates runs: globals of one run are gone in the next', async () => {
    await runtime.run('leaked = 42', {}, { timeoutMs: 200, memoryBytes: 1024 * 1024 })
    expect(await runtime.run('return leaked', {}, { timeoutMs: 200, memoryBytes: 1024 * 1024 })).toBeNull()
  })

  it('runs a UI extension script through the sandbox API', async () => {
    const result = await runClientLua(runtime, `
      local s = ctx.station
      ui.badge(s.name .. ' ' .. fmt.percent(87.456, 1), 'green')
      ui.toast('checked ' .. ctx.route.path)
      print('status', s.status)
      return s.status == 'running'
    `, { route: { path: '/dashboard/stations/1' }, zone: 'MachineDetails', station: { id: '1', name: 'ST-01', status: 'running', secret: 'x' } })
    expect(result.error).toBeUndefined()
    expect(result.success).toBe(true)
    expect(result.returnValue).toBe(true)
    expect(result.effects.badges).toEqual([{ label: 'ST-01 87.5%', color: 'green' }])
    expect(result.effects.toasts).toEqual([{ message: 'checked /dashboard/stations/1', level: 'info' }])
    expect(result.output).toEqual(['status\trunning'])
  })
})
