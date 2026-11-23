import wasmUrl from 'wasmoon/dist/glue.wasm?url'
import type { BrowserLuaLimits, BrowserLuaRuntime } from './runtime'
import { ALLOWED_LIBRARIES, BLOCKED_BASE_GLOBALS } from './runtime'

/**
 * URL of wasmoon's WebAssembly binary as Vite serves / emits it (an asset URL only: this module is itself loaded
 * lazily by `useBrowserLua`, and the binary is fetched when a runtime is created).
 */
export const WASMOON_WASM_URL: string = wasmUrl

/**
 * wasmoon (MIT) implementation of {@link BrowserLuaRuntime}. The WebAssembly module is compiled once per factory;
 * every run gets a fresh `lua_State` (no state leaks between runs) with allocation tracing for the memory limit
 * and wasmoon's instruction hook for the time limit. JS objects are copied into Lua tables (no proxies, no
 * injected objects), so a script can never reach a DOM node, `window` or `fetch`: it sees exactly the plain
 * values and functions passed in `globals`.
 */
export async function createWasmoonRuntime(options: { wasmUri?: string } = {}): Promise<BrowserLuaRuntime> {
  const wasmoon = await import('wasmoon')
  const factory = new wasmoon.LuaFactory(options.wasmUri)

  type Engine = Awaited<ReturnType<typeof factory.createEngine>>
  const newEngine = async (): Promise<Engine> => {
    const engine = await factory.createEngine({ openStandardLibs: false, injectObjects: false, enableProxy: false, traceAllocations: true })
    for (const library of ALLOWED_LIBRARIES) engine.global.loadLibrary(library as never)
    for (const name of BLOCKED_BASE_GLOBALS) engine.global.set(name, undefined)
    return engine
  }

  // A long-lived state only for compiling (check never runs code).
  const checker = await newEngine()

  return {
    check(code: string, chunkName = 'script'): string | null {
      const global = checker.global
      const top = global.getTop()
      try {
        global.loadString(code, `=${chunkName}`)
        return null
      } catch (caught) {
        return caught instanceof Error ? caught.message : String(caught)
      } finally {
        global.setTop(top)
      }
    },

    async run(code: string, globals: Record<string, unknown>, limits: BrowserLuaLimits, chunkName = 'script'): Promise<unknown> {
      const engine = await newEngine()
      try {
        for (const [name, value] of Object.entries(globals)) engine.global.set(name, value)
        engine.global.setMemoryMax(engine.global.getMemoryUsed() + limits.memoryBytes)
        const thread = engine.global.newThread()
        thread.loadString(code, `=${chunkName}`)
        const values = await thread.run(0, { timeout: limits.timeoutMs })
        return values[0]
      } catch (caught) {
        const message = caught instanceof Error ? caught.message : String(caught)
        if (/timeout exceeded/i.test(message)) throw new Error(`Script exceeded its ${limits.timeoutMs} ms time limit.`, { cause: caught })
        if (/not enough memory/i.test(message)) throw new Error(`Script exceeded its ${Math.round(limits.memoryBytes / 1024)} KB memory limit.`, { cause: caught })
        throw caught instanceof Error ? caught : new Error(message)
      } finally {
        engine.global.close()
      }
    }
  }
}
