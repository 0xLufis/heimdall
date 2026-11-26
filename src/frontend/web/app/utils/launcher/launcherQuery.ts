import type { LauncherQuery, LauncherScope, LauncherScopeId } from '~/types/launcher'

/**
 * Keyword scoping of the launcher (Vue-free, unit-tested), like Alfred keywords or Raycast commands.
 *
 * A letter keyword followed by a space (`t `, `s ` ...) or a symbol keyword on its own (`>`, `=`,
 * `?`) at the start of the input turns into a scope chip; the rest of the input is the search text.
 * Tab on a bare letter keyword (`t`) does the same; Backspace in an empty scoped input leaves the
 * scope.
 */

export const LAUNCHER_SCOPES: readonly LauncherScope[] = [
  { id: 'tickets', keyword: 't', label: 'Tickets', placeholder: 'Search tickets by number, title, station or assignee...', icon: 'i-lucide-ticket' },
  { id: 'tasks', keyword: 'k', label: 'Tasks', placeholder: 'Search tasks by key (TASK-000025) or title...', icon: 'i-lucide-list-checks' },
  { id: 'stations', keyword: 's', label: 'Stations', placeholder: 'Search stations by name, id, CAD handle or line...', icon: 'i-lucide-factory' },
  { id: 'controllers', keyword: 'c', label: 'Controllers', placeholder: 'Search controllers by hostname, IP or MAC...', icon: 'i-lucide-cpu' },
  { id: 'inventory', keyword: 'i', label: 'Inventory', placeholder: 'Search parts by name, serial, manufacturer or location...', icon: 'i-lucide-package' },
  { id: 'people', keyword: 'u', label: 'People', placeholder: 'Search people by name or e-mail...', icon: 'i-lucide-user' },
  { id: 'pages', keyword: 'g', label: 'Go to page', placeholder: 'Jump to a page...', icon: 'i-lucide-panels-top-left' },
  { id: 'commands', keyword: '>', label: 'Commands', placeholder: 'Run a command...', icon: 'i-lucide-terminal' },
  { id: 'calculator', keyword: '=', label: 'Calculator', placeholder: 'Calculate (2*(3+4)) or convert (10 bar to psi)...', icon: 'i-lucide-calculator' },
  { id: 'help', keyword: '?', label: 'Help', placeholder: 'Keywords and shortcuts', icon: 'i-lucide-circle-help' }
] as const

const BY_ID = new Map<LauncherScopeId, LauncherScope>(LAUNCHER_SCOPES.map(s => [s.id, s]))
const BY_KEYWORD = new Map<string, LauncherScope>(LAUNCHER_SCOPES.map(s => [s.keyword, s]))

const isSymbolKeyword = (keyword: string) => !/^[a-z]$/i.test(keyword)

export function scopeById(id: LauncherScopeId | null | undefined): LauncherScope | null {
  return id ? BY_ID.get(id) ?? null : null
}

/**
 * The scope a typed input switches to: `t foo` -> tickets / `foo`, `>open` -> commands / `open`.
 * Null when the input does not start with a keyword. Letter keywords need the space, so a word
 * that merely starts with the letter (`tool`) stays a search.
 */
export function detectScopeKeyword(raw: string): { scope: LauncherScopeId; rest: string } | null {
  const input = raw ?? ''
  const first = input.charAt(0)
  const symbol = BY_KEYWORD.get(first)
  if (symbol && isSymbolKeyword(symbol.keyword)) return { scope: symbol.id, rest: input.slice(1).trimStart() }
  const letter = /^([a-z]) (.*)$/is.exec(input)
  if (letter) {
    const scope = BY_KEYWORD.get(letter[1]!.toLowerCase())
    if (scope && !isSymbolKeyword(scope.keyword)) return { scope: scope.id, rest: letter[2] ?? '' }
  }
  return null
}

/** Scope a bare letter keyword completes to on Tab (`t` -> tickets), or null. */
export function completeKeyword(raw: string): LauncherScopeId | null {
  const scope = BY_KEYWORD.get((raw ?? '').trim().toLowerCase())
  return scope ? scope.id : null
}

export function parseLauncherQuery(raw: string, scope: LauncherScopeId | null): LauncherQuery {
  const input = raw ?? ''
  return { raw: input, text: input.trim(), scope }
}
