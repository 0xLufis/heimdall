import { LUA_API_REFERENCE } from '../luaApiReference'

/**
 * Diagnostics for the script editor: the browser runtime's compile error (exact, Lua 5.4) plus light lint rules
 * that need no engine. Server scripts run on MoonSharp (Lua 5.2 dialect), so Lua 5.3+ syntax the browser accepts
 * is flagged for them.
 */

export type LuaDiagnosticSeverity = 'error' | 'warning' | 'info'

export interface LuaDiagnostic {
  line: number
  message: string
  severity: LuaDiagnosticSeverity
  source: 'syntax' | 'lint'
}

export type LuaLintTarget = 'server' | 'browser'

/** `script:12: 'end' expected near <eof>` → { line: 12, message: "'end' expected near <eof>" }. */
export function parseLuaError(message: string): { line: number; message: string } {
  const match = /^(?:\[string "[^"]*"\]|[\w.-]+):(\d+):\s*(.*)$/s.exec(message.trim())
  if (match) return { line: Number(match[1]), message: match[2]!.trim() }
  return { line: 1, message: message.trim() }
}

/** The compile error as a diagnostic (null when the code compiles). */
export function syntaxDiagnostic(error: string | null): LuaDiagnostic | null {
  if (!error) return null
  const parsed = parseLuaError(error)
  return { line: parsed.line, message: parsed.message, severity: 'error', source: 'syntax' }
}

/**
 * Blanks out comments and string literals (keeping line breaks and lengths) so the lint rules only see code.
 * Handles `--` and `--[[ ]]` comments, quoted strings with escapes and `[[ ]]` / `[==[ ]==]` long strings.
 */
export function stripCommentsAndStrings(code: string): string {
  let out = ''
  let i = 0
  const blank = (text: string) => text.replace(/[^\n]/g, ' ')
  while (i < code.length) {
    const rest = code.slice(i)
    const longOpen = /^(--)?\[(=*)\[/.exec(rest)
    if (longOpen) {
      const close = `]${longOpen[2]}]`
      const end = code.indexOf(close, i + longOpen[0].length)
      const stop = end < 0 ? code.length : end + close.length
      out += blank(code.slice(i, stop))
      i = stop
      continue
    }
    if (rest.startsWith('--')) {
      const end = code.indexOf('\n', i)
      const stop = end < 0 ? code.length : end
      out += blank(code.slice(i, stop))
      i = stop
      continue
    }
    const ch = code[i]!
    if (ch === '"' || ch === '\'') {
      let j = i + 1
      while (j < code.length && code[j] !== ch && code[j] !== '\n') j += code[j] === '\\' ? 2 : 1
      const stop = Math.min(code.length, j + 1)
      out += ch + blank(code.slice(i + 1, stop - 1)) + (code[stop - 1] === ch ? ch : ' ')
      i = stop
      continue
    }
    out += ch
    i++
  }
  return out
}

const SANDBOX_LIBRARIES = ['os', 'io', 'debug', 'package', 'coroutine']
const SANDBOX_FUNCTIONS = ['require', 'dofile', 'loadfile', 'load', 'loadstring', 'collectgarbage', 'rawset', 'rawget']
const SERVER_ONLY_MISSING = ['pcall', 'xpcall', 'setmetatable', 'getmetatable']

const KNOWN_GLOBALS = new Set([
  'machines', 'telemetry', 'tickets', 'tasks', 'groupings', 'events', 'ui', 'fmt', 'ctx', 'print', 'string', 'table', 'math',
  'utf8', 'bit32', '_G', '_VERSION', 'assert', 'error', 'ipairs', 'pairs', 'next', 'select', 'tonumber', 'tostring',
  'type', 'unpack', 'pack', 'pcall', 'xpcall', 'setmetatable', 'getmetatable'
])

/** Browser API (`ui`, `fmt`) a client script may call. */
export const BROWSER_API: Record<string, string[]> = {
  ui: ['toast', 'badge'],
  fmt: ['number', 'percent', 'duration', 'datetime', 'relative']
}

function declaredNames(code: string): Set<string> {
  const names = new Set<string>()
  const add = (list: string) => list.split(',').map(n => n.replace(/<\w+>/, '').trim()).filter(Boolean).forEach(n => names.add(n))
  for (const m of code.matchAll(/\blocal\s+function\s+([A-Za-z_]\w*)/g)) names.add(m[1]!)
  for (const m of code.matchAll(/\blocal\s+(?!function\b)([A-Za-z_][\w\s,<>]*?)(?:=|\n|$)/g)) add(m[1]!)
  for (const m of code.matchAll(/\bfunction\s*[\w.:]*\s*\(([^)]*)\)/g)) add(m[1]!.replace('...', ''))
  for (const m of code.matchAll(/\bfor\s+([\w\s,]+?)\s*(?:=|\bin\b)/g)) add(m[1]!)
  return names
}

/** Lint rules over the code (comments and strings ignored). */
export function lintLua(code: string, target: LuaLintTarget = 'server'): LuaDiagnostic[] {
  const diagnostics: LuaDiagnostic[] = []
  const stripped = stripCommentsAndStrings(code)
  const lines = stripped.split('\n')
  const declared = declaredNames(stripped)
  const apis: Record<string, string[]> = target === 'browser'
    ? BROWSER_API
    : Object.fromEntries(LUA_API_REFERENCE.map(g => [g.global, g.functions.map(f => f.name)]))
  const reported = new Set<string>()
  const report = (line: number, severity: LuaDiagnosticSeverity, message: string) => {
    const key = `${line}:${message}`
    if (reported.has(key)) return
    reported.add(key)
    diagnostics.push({ line, severity, message, source: 'lint' })
  }

  lines.forEach((text, index) => {
    const line = index + 1
    for (const lib of SANDBOX_LIBRARIES) {
      if (new RegExp(`(^|[^\\w.])${lib}\\s*[.:]`).test(text)) report(line, 'error', `'${lib}' is not available in the sandbox.`)
    }
    const blockedCalls = target === 'server' ? [...SANDBOX_FUNCTIONS, ...SERVER_ONLY_MISSING] : SANDBOX_FUNCTIONS
    for (const fn of blockedCalls) {
      if (new RegExp(`(^|[^\\w.:])${fn}\\s*\\(`).test(text)) report(line, 'error', `'${fn}' is not available in the sandbox.`)
    }
    for (const m of text.matchAll(/(^|[^\w.:])([A-Za-z_]\w*)\s*[.:]\s*([A-Za-z_]\w*)\s*\(/g)) {
      const [, , global, fn] = m
      const known = apis[global!]
      if (known && !known.includes(fn!) && !declared.has(global!)) report(line, 'warning', `${global}.${fn} is not part of the ${target === 'browser' ? 'browser' : 'Lua'} API.`)
      if (target === 'browser' && LUA_API_REFERENCE.some(g => g.global === global && g.global !== 'ui') && !declared.has(global!)) {
        report(line, 'error', `'${global}' is a server API; browser scripts are read-only (use a server-side handler).`)
      }
    }
    if (target === 'server') {
      if (/\/\//.test(text)) report(line, 'warning', 'Integer division \'//\' is Lua 5.3+; the server runtime (MoonSharp, Lua 5.2) rejects it.')
      if (/<<|>>|[^~<>=]&[^&]|[\w)\]]\s*\|\s*[\w(]|[\w)\]]\s*~\s*[\w(]/.test(text)) {
        report(line, 'warning', 'Bitwise operators are Lua 5.3+; on the server use bit32.* instead.')
      }
      if (/<\s*(const|close)\s*>/.test(text)) report(line, 'warning', 'Variable attributes (<const>, <close>) are Lua 5.4; the server runtime rejects them.')
    }
    const assignment = /^\s*([A-Za-z_]\w*)\s*=(?!=)/.exec(text)
    if (assignment && !declared.has(assignment[1]!) && !KNOWN_GLOBALS.has(assignment[1]!)) {
      report(line, 'info', `'${assignment[1]}' is assigned without 'local' (a global for the rest of the run).`)
    }
  })
  return diagnostics.sort((a, b) => a.line - b.line)
}
