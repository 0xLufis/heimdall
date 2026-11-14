import { ref, shallowRef } from 'vue'
import type { BrowserLuaRuntime } from '~/utils/lua/browser/runtime'
import { lintLua, syntaxDiagnostic, type LuaDiagnostic, type LuaLintTarget } from '~/utils/lua/browser/lint'
import { runClientLua, type ClientLuaContextInput, type ClientLuaRunResult } from '~/utils/lua/browser/sandbox'

type RuntimeFactory = () => Promise<BrowserLuaRuntime>

/** wasmoon and its WebAssembly binary are fetched on first use, client-side only (never in SSR or the entry bundle). */
const defaultFactory: RuntimeFactory = async () => {
  const [{ createWasmoonRuntime }, wasm] = await Promise.all([
    import('~/utils/lua/browser/wasmoonRuntime'),
    import('wasmoon/dist/glue.wasm?url')
  ])
  return createWasmoonRuntime({ wasmUri: wasm.default })
}

let factory: RuntimeFactory = defaultFactory
let runtimePromise: Promise<BrowserLuaRuntime> | null = null

/** Tests: replace the engine (null restores wasmoon). */
export function setBrowserLuaRuntimeFactory(next: RuntimeFactory | null) {
  factory = next ?? defaultFactory
  runtimePromise = null
}

/** The shared browser Lua runtime, loaded once on first use. Rejects on the server. */
export function loadBrowserLuaRuntime(): Promise<BrowserLuaRuntime> {
  if (typeof window === 'undefined') return Promise.reject(new Error('The browser Lua runtime is client-only.'))
  if (!runtimePromise) {
    runtimePromise = factory().catch((caught) => {
      runtimePromise = null // a failed download may be retried
      throw caught
    })
  }
  return runtimePromise
}

/**
 * Lua in the browser: instant syntax check + lint for the script editor, and the client sandbox for UI extension
 * scripts. `ready` turns true once the runtime loaded; `loadError` says why it could not (the editor then falls
 * back to lint only and server-side runs).
 */
export function useBrowserLua() {
  const runtime = shallowRef<BrowserLuaRuntime | null>(null)
  const ready = ref(false)
  const loadError = ref<string | null>(null)

  async function ensure(): Promise<BrowserLuaRuntime | null> {
    if (runtime.value) return runtime.value
    try {
      runtime.value = await loadBrowserLuaRuntime()
      ready.value = true
      loadError.value = null
    } catch (caught) {
      loadError.value = caught instanceof Error ? caught.message : 'The browser Lua runtime could not be loaded.'
    }
    return runtime.value
  }

  /** Compile error (if the runtime is loaded) plus lint diagnostics, without a server round-trip. */
  async function diagnose(code: string, target: LuaLintTarget = 'server'): Promise<LuaDiagnostic[]> {
    const engine = await ensure()
    const syntax = engine ? syntaxDiagnostic(engine.check(code)) : null
    // Lint on code that does not compile only adds noise next to the real error.
    return syntax ? [syntax] : lintLua(code, target)
  }

  async function runInBrowser(code: string, context: ClientLuaContextInput): Promise<ClientLuaRunResult> {
    const engine = await ensure()
    if (!engine) {
      return { success: false, error: loadError.value ?? 'The browser Lua runtime is not available.', output: [], effects: { toasts: [], badges: [] }, durationMs: 0 }
    }
    return runClientLua(engine, code, context)
  }

  return { ready, loadError, ensure, diagnose, runInBrowser }
}
