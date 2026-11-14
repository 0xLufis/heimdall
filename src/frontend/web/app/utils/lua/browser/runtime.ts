/**
 * Browser Lua runtime contract. The real implementation is wasmoon (Lua 5.4 compiled to WebAssembly,
 * `wasmoonRuntime.ts`), loaded with a dynamic import on the client only, so neither the SSR bundle nor the
 * initial client bundle carries it. Tests substitute a fake (see `useBrowserLua.setBrowserLuaRuntimeFactory`).
 *
 * The browser runtime is for UI-side scripting: syntax checking while typing and read-only UI extension
 * scripts. Anything that writes plant data stays on the server (MoonSharp sandbox).
 */

export interface BrowserLuaLimits {
  /** Wall-clock budget of one run (checked every 1000 VM instructions). */
  timeoutMs: number
  /** Most bytes the run may allocate on top of the fresh state. */
  memoryBytes: number
}

export interface BrowserLuaRuntime {
  /** Compiles `code` without running it: null when it compiles, otherwise Lua's error message. */
  check(code: string, chunkName?: string): string | null
  /**
   * Runs `code` in a fresh Lua state that has only the safe standard libraries (base without load/require/
   * dofile, string, table, math, utf8) plus `globals` (plain data and JS functions). Resolves with the chunk's
   * first return value; rejects with the Lua error (syntax, runtime, timeout, memory).
   */
  run(code: string, globals: Record<string, unknown>, limits: BrowserLuaLimits, chunkName?: string): Promise<unknown>
}

/** Base-library functions removed from every browser Lua state (code loading, GC control, raw access). */
export const BLOCKED_BASE_GLOBALS = [
  'dofile', 'loadfile', 'load', 'loadstring', 'require', 'collectgarbage', 'rawset', 'rawget', 'rawequal', 'rawlen'
] as const

/** Standard libraries a browser Lua state gets (no io, os, debug, package, coroutine). */
export const ALLOWED_LIBRARIES = ['_G', 'string', 'table', 'math', 'utf8'] as const
