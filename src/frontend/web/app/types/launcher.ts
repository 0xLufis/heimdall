/**
 * Types of the global launcher (Ctrl/Cmd+K). They live here (not in `utils/` or `composables/`, which
 * Nuxt auto-imports) so every name has exactly one exporting module; import them explicitly.
 *
 * A launcher query is answered by providers ("runners", as KRunner calls them). Each provider belongs
 * to a scope (tickets, stations, commands ...), matches the query locally or remotely and returns
 * results; every result carries what its rows, its preview pane and its action panel need, so the
 * launcher never has to ask a page for more.
 */

/** Scopes a query can be narrowed to with a keyword (`t `, `s `, `>` ...). */
export type LauncherScopeId =
  | 'tickets'
  | 'tasks'
  | 'stations'
  | 'controllers'
  | 'inventory'
  | 'people'
  | 'pages'
  | 'commands'
  | 'calculator'
  | 'help'

/** A keyword that scopes the query, like an Alfred keyword or a Raycast command. */
export interface LauncherScope {
  id: LauncherScopeId
  /** What the user types: a letter followed by a space (`t `), or a symbol on its own (`>`). */
  keyword: string
  label: string
  /** Placeholder of the input while the scope is active. */
  placeholder: string
  icon: string
}

/** A parsed launcher input. */
export interface LauncherQuery {
  /** The input as typed (without a keyword that became the scope chip). */
  raw: string
  /** Trimmed search text. */
  text: string
  /** Active scope, or null for a global query. */
  scope: LauncherScopeId | null
}

/** Kind of thing a result stands for; entity kinds match the backend search kinds. */
export type LauncherResultKind =
  | 'station'
  | 'controller'
  | 'ticket'
  | 'task'
  | 'user'
  | 'inventory'
  | 'page'
  | 'command'
  | 'calculation'
  | 'help'
  | 'qr'

/** How a result's action is carried out. */
export interface LauncherAction {
  id: string
  label: string
  /** Iconify name (`i-lucide-...`). */
  icon?: string
  /** Keyboard hint shown next to the label (display only). */
  hint?: string
  /** In-app path (with query) to navigate to. */
  route?: string
  /** Opens `route` in a new browser tab. */
  newTab?: boolean
  /** Text put on the clipboard. */
  copy?: string
  /** Anything else (a request, a theme switch ...). */
  run?: (context: LauncherRunContext) => void | Promise<void>
  /** Keeps the launcher open after the action (e.g. "Show QR"). */
  keepOpen?: boolean
  /** Destructive or consequential: shown last, in the danger style. */
  danger?: boolean
}

/** One labelled value of the preview pane. */
export interface LauncherPreviewField {
  label: string
  value: string
  /** Colour hint of the value (status chips). */
  tone?: 'ok' | 'warn' | 'bad' | 'muted'
}

/** What the preview pane shows for a result (computed from the result, no extra request). */
export interface LauncherPreview {
  title: string
  subtitle?: string
  description?: string
  fields: LauncherPreviewField[]
}

/** One row of the launcher. Results are plain frozen objects: nothing in them is reactive. */
export interface LauncherResult {
  /** Unique within the launcher: `<provider>:<entity id>`. */
  id: string
  providerId: string
  kind: LauncherResultKind
  title: string
  subtitle?: string
  /** Short tag at the end of the row (status, ticket number ...). */
  badge?: string
  /** Colour of the badge. */
  badgeTone?: LauncherPreviewField['tone']
  icon: string
  /** Final relevance (match x provider weight + boosts), filled in by the ranking. */
  score: number
  /**
   * Relevance the provider vouches for, in (0, 1] (a server hit's score, a calculation). Such a
   * result is kept even when the query is no fuzzy subsequence of its fields (server typo matches).
   * Without it the ranking keeps the result only when the query fuzzy-matches its fields.
   */
  baseScore?: number
  /** Positions of `title` characters that matched the query (for highlighting). */
  matches?: number[]
  /** Texts the result is matched on, most important first (title first). */
  searchFields: string[]
  /**
   * Identifiers that count as an exact hit (ticket number, hostname, CAD handle, station id ...):
   * typing one of them in full puts the result on top.
   */
  exactKeys?: string[]
  /** Key of the result in the per-user frecency store (`<kind>:<id>`), absent for transient rows. */
  frecencyKey?: string
  /** Primary action first, the secondary one (Shift+Enter) second, then the rest of the panel. */
  actions: LauncherAction[]
  preview?: LauncherPreview
  /** Text Tab puts into the input instead of opening the action panel (keyword help rows). */
  completion?: string
}

/** A group of results of one provider, as rendered. */
export interface LauncherGroup {
  providerId: string
  label: string
  results: LauncherResult[]
  /** Link of "Show all" (the full results page of the query), when the provider has more. */
  showAllRoute?: string
}

/** Services an action may use when it runs. Created by the launcher dialog, injected into providers. */
export interface LauncherRunContext {
  navigate: (route: string, options?: { newTab?: boolean }) => void | Promise<void>
  copy: (text: string, label?: string) => void | Promise<void>
  notify: (message: string, tone?: 'success' | 'error') => void
  /** JSON request to the BFF. */
  request: <T = unknown>(url: string, options?: { method?: string; body?: unknown; signal?: AbortSignal }) => Promise<T>
  /** Replaces the launcher input (and scope), e.g. to ask for an argument. */
  setQuery: (raw: string, scope?: LauncherScopeId | null) => void
  /**
   * Asks for an argument: scopes the launcher to `scope` and runs the action `actionId` of the
   * result the user then picks (e.g. "Open telemetry for a station..." -> pick a station).
   */
  pickEntity: (scope: LauncherScopeId, actionId: string, label: string) => void
  /** Shows a QR code of `text` in the preview pane. */
  showQr: (text: string, title: string) => void
  close: () => void
}

/** What providers may read while matching (session data, current page, frecency). */
export interface LauncherMatchContext {
  /** Path + query of the page under the launcher. */
  currentRoute: string
  /** Browser origin for copied links and QR codes ('' outside a browser). */
  origin: string
  userName?: string
  isModuleEnabled: (module: 'ticketing' | 'inventory' | 'telemetry') => boolean
  /** Frecency boost in [0, 1] of a result key. */
  frecency: (key: string) => number
  /** The user's recent results (most recent first), optionally of one kind. */
  recent: (kind?: LauncherResultKind, limit?: number) => LauncherResult[]
  /** True when the current query runs scoped (providers then return more rows). */
  scoped: boolean
}

/**
 * A runner. `match` answers a query: synchronously for local providers (every keystroke), as a
 * promise for remote ones (debounced, aborted through `signal` when the query changes).
 */
export interface LauncherProvider {
  id: string
  label: string
  /**
   * Scope the provider belongs to; it answers global queries too unless `scopedOnly`. A provider
   * without a scope and with `scopedOnly` only fills the empty launcher (recent items).
   */
  scope?: LauncherScopeId
  /** Answers only when its scope is active (e.g. the help list). */
  scopedOnly?: boolean
  /** Remote providers are debounced and run with an abort signal. */
  remote?: boolean
  /** Multiplies the match score; 1 is neutral (entities), lower for pages / commands. */
  weight: number
  /** Shortest text a global query needs before this provider answers. Default 0. */
  minQueryLength?: number
  /** Group order among equally relevant groups (lower first). */
  order: number
  match: (query: LauncherQuery, signal: AbortSignal, context: LauncherMatchContext) => LauncherResult[] | Promise<LauncherResult[]>
  /** Rows of the empty launcher (recent items, page context, suggestions). */
  emptyState?: (context: LauncherMatchContext) => LauncherResult[]
  /** Link of the full results page for a query, when the provider has one. */
  showAllRoute?: (query: LauncherQuery) => string | undefined
}
