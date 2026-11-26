import type { LauncherAction, LauncherMatchContext, LauncherProvider, LauncherResult, LauncherResultKind } from '~/types/launcher'
import { createTicketLink, telemetryLink, ticketsOfStationLink } from '../contextMenuActions'
import { convertUnits, evaluateExpression, formatNumber, looksLikeArithmetic } from './calculator'
import type { FrecencyEntry } from './frecency'
import { LAUNCHER_SCOPES } from './launcherQuery'

/**
 * Local launcher providers (Vue-free, unit-tested): pages, commands, calculator, help, recent
 * items and the current page's entity. They answer synchronously on every keystroke; the ranking
 * filters their candidates by fuzzy match, so `match` simply returns everything it offers.
 */

const freeze = (result: Omit<LauncherResult, 'score'> & { score?: number }): LauncherResult =>
  Object.freeze({ score: 0, ...result })

// ------------------------------------------------------------------ pages

export interface LauncherPageEntry {
  title: string
  route: string
  icon?: string
  /** Sidebar section, matched too ("Telemetry" finds every telemetry page). */
  section?: string
}

export function pageResult(page: LauncherPageEntry): LauncherResult {
  return freeze({
    id: `pages:${page.route}`,
    providerId: 'pages',
    kind: 'page',
    title: page.title,
    subtitle: page.section ? `${page.section} · ${page.route}` : page.route,
    icon: page.icon || 'i-lucide-file',
    searchFields: [page.title, page.section ?? '', page.route].filter(Boolean),
    frecencyKey: `page:${page.route}`,
    actions: [{ id: 'open', label: 'Open page', icon: 'i-lucide-arrow-right', route: page.route }]
  })
}

export function createPagesProvider(pages: () => readonly LauncherPageEntry[]): LauncherProvider {
  return {
    id: 'pages',
    label: 'Pages',
    scope: 'pages',
    weight: 0.85,
    minQueryLength: 1,
    order: 60,
    match: () => pages().map(pageResult)
  }
}

// ------------------------------------------------------------------ commands

export interface LauncherCommand {
  id: string
  title: string
  subtitle?: string
  icon: string
  /** Extra words the command is found by ("dark", "logout" ...). */
  keywords?: string[]
  /** Shown in the empty launcher. */
  suggested?: boolean
  /** Hidden when this returns false (module off, missing permission). */
  available?: (context: LauncherMatchContext) => boolean
  action: LauncherAction
  /** Further panel entries. */
  more?: LauncherAction[]
}

export function commandResult(command: LauncherCommand): LauncherResult {
  return freeze({
    id: `commands:${command.id}`,
    providerId: 'commands',
    kind: 'command',
    title: command.title,
    subtitle: command.subtitle,
    icon: command.icon,
    searchFields: [command.title, ...(command.keywords ?? []), command.subtitle ?? ''].filter(Boolean),
    frecencyKey: `command:${command.id}`,
    actions: [command.action, ...(command.more ?? [])]
  })
}

export function createCommandsProvider(commands: () => readonly LauncherCommand[]): LauncherProvider {
  const visible = (context: LauncherMatchContext) => commands().filter(c => !c.available || c.available(context))
  return {
    id: 'commands',
    label: 'Commands',
    scope: 'commands',
    weight: 0.8,
    minQueryLength: 2,
    order: 70,
    match: (_query, _signal, context) => visible(context).map(commandResult),
    emptyState: context => visible(context).filter(c => c.suggested).map(commandResult)
  }
}

/**
 * The built-in commands. Navigation-only commands are routes; the rest get their effect from
 * the caller (`toggleTheme`, `signOut`), which keeps this module free of Vue and auth state.
 */
export function builtInCommands(effects: { toggleTheme: () => void; signOut: () => void | Promise<void>; userName: () => string | undefined }): LauncherCommand[] {
  const ticketing = (c: LauncherMatchContext) => c.isModuleEnabled('ticketing')
  const telemetry = (c: LauncherMatchContext) => c.isModuleEnabled('telemetry')
  return [
    {
      id: 'create-ticket',
      title: 'Create incident ticket',
      icon: 'i-lucide-circle-plus',
      keywords: ['new ticket', 'report', 'incident'],
      suggested: true,
      available: ticketing,
      action: { id: 'run', label: 'Create ticket', icon: 'i-lucide-arrow-right', route: '/dashboard/tickets/new' },
      more: [{ id: 'for-station', label: 'For a station...', icon: 'i-lucide-factory', keepOpen: true, run: ctx => ctx.pickEntity('stations', 'create-ticket', 'Create ticket for') }]
    },
    {
      id: 'line-stop',
      title: 'Raise a line stop',
      subtitle: 'New critical incident with the line stop flag set',
      icon: 'i-lucide-octagon-alert',
      keywords: ['andon', 'stop', 'emergency', 'down'],
      available: ticketing,
      action: { id: 'run', label: 'Raise line stop', icon: 'i-lucide-arrow-right', route: '/dashboard/tickets/new?lineStop=1' }
    },
    {
      id: 'station-telemetry',
      title: 'Open telemetry for a station...',
      icon: 'i-lucide-activity',
      keywords: ['live', 'signals', 'diagnostics'],
      suggested: true,
      available: telemetry,
      action: { id: 'run', label: 'Pick a station', icon: 'i-lucide-arrow-right', keepOpen: true, run: ctx => ctx.pickEntity('stations', 'telemetry', 'Telemetry for') }
    },
    {
      id: 'station-map',
      title: 'Show a station on the plant map...',
      icon: 'i-lucide-map-pin',
      keywords: ['map', 'locate', 'floor plan'],
      action: { id: 'run', label: 'Pick a station', icon: 'i-lucide-arrow-right', keepOpen: true, run: ctx => ctx.pickEntity('stations', 'map', 'Show on map') }
    },
    {
      id: 'open-map',
      title: 'Open plant map',
      icon: 'i-lucide-map',
      keywords: ['floor', 'layout', 'dxf'],
      suggested: true,
      action: { id: 'run', label: 'Open map', icon: 'i-lucide-arrow-right', route: '/dashboard/map' }
    },
    {
      id: 'my-tickets',
      title: 'My tickets',
      icon: 'i-lucide-user-check',
      keywords: ['assigned', 'mine'],
      available: c => ticketing(c) && !!c.userName,
      action: {
        id: 'run',
        label: 'Open',
        icon: 'i-lucide-arrow-right',
        run: ctx => ctx.navigate(`/dashboard/tickets?technician=${encodeURIComponent(effects.userName() ?? '')}`)
      }
    },
    {
      id: 'toggle-theme',
      title: 'Toggle dark / light theme',
      icon: 'i-lucide-sun-moon',
      keywords: ['dark mode', 'light mode', 'appearance', 'colour', 'color'],
      action: { id: 'run', label: 'Toggle theme', icon: 'i-lucide-arrow-right', keepOpen: true, run: () => effects.toggleTheme() }
    },
    {
      id: 'settings',
      title: 'Open settings',
      icon: 'i-lucide-settings',
      keywords: ['profile', 'account', 'preferences'],
      action: { id: 'run', label: 'Open', icon: 'i-lucide-arrow-right', route: '/dashboard/settings' }
    },
    {
      id: 'shortcuts',
      title: 'Show launcher keywords and shortcuts',
      icon: 'i-lucide-keyboard',
      keywords: ['help', 'keys', 'hotkeys'],
      action: { id: 'run', label: 'Show', icon: 'i-lucide-arrow-right', keepOpen: true, run: ctx => ctx.setQuery('', 'help') }
    },
    {
      id: 'sign-out',
      title: 'Sign out',
      icon: 'i-lucide-log-out',
      keywords: ['logout', 'log off'],
      action: { id: 'run', label: 'Sign out', icon: 'i-lucide-log-out', danger: true, run: () => effects.signOut() }
    }
  ]
}

// ------------------------------------------------------------------ calculator

export function calculationResult(text: string): LauncherResult | null {
  const conversion = convertUnits(text)
  let display: string
  let subtitle: string
  if (conversion) {
    display = `${formatNumber(conversion.result)} ${conversion.toLabel}`
    subtitle = `${formatNumber(conversion.value)} ${conversion.fromLabel} =`
  } else {
    const value = evaluateExpression(text)
    if (value === null) return null
    display = formatNumber(value)
    subtitle = `${text.trim()} =`
  }
  const plain = display.split(' ')[0]!
  return freeze({
    id: `calculator:${text.trim()}`,
    providerId: 'calculator',
    kind: 'calculation',
    title: display,
    subtitle,
    icon: 'i-lucide-calculator',
    baseScore: 1,
    searchFields: [],
    actions: [
      { id: 'copy', label: 'Copy result', icon: 'i-lucide-copy', copy: plain },
      { id: 'copy-with-unit', label: 'Copy with unit', icon: 'i-lucide-copy', copy: display }
    ]
  })
}

export function createCalculatorProvider(): LauncherProvider {
  return {
    id: 'calculator',
    label: 'Calculator',
    scope: 'calculator',
    weight: 1.1,
    minQueryLength: 2,
    order: 0,
    match: (query) => {
      const text = query.text
      if (!text) return []
      // Global queries only get a calculation when the text clearly is one.
      if (!query.scope && !looksLikeArithmetic(text) && !convertUnits(text)) return []
      const result = calculationResult(text)
      return result ? [result] : []
    }
  }
}

// ------------------------------------------------------------------ help

/** Keyboard shortcuts listed by `?`. */
export const LAUNCHER_SHORTCUTS: ReadonlyArray<{ keys: string; label: string }> = [
  { keys: 'Ctrl/Cmd+K  or  /', label: 'Open the launcher anywhere' },
  { keys: 'Up / Down', label: 'Move through the results' },
  { keys: 'Enter', label: 'Run the primary action' },
  { keys: 'Ctrl/Cmd+Enter', label: 'Open in a new tab' },
  { keys: 'Shift+Enter', label: 'Run the secondary action' },
  { keys: 'Tab  or  Ctrl+.', label: 'Show all actions of the result (Tab completes a keyword first)' },
  { keys: 'Alt+1 ... Alt+9', label: 'Run the first action of the n-th visible result' },
  { keys: 'Backspace', label: 'Leave the keyword scope (in an empty input)' },
  { keys: 'Esc', label: 'Close the action panel, then the launcher' }
]

export function createHelpProvider(): LauncherProvider {
  const rows = (): LauncherResult[] => [
    ...LAUNCHER_SCOPES.filter(s => s.id !== 'help').map(scope => freeze({
      id: `help:scope:${scope.id}`,
      providerId: 'help',
      kind: 'help',
      title: `${scope.keyword.length === 1 && /[a-z]/.test(scope.keyword) ? `${scope.keyword} ␣` : scope.keyword}   ${scope.label}`,
      subtitle: scope.placeholder,
      icon: scope.icon,
      searchFields: [scope.label, scope.keyword],
      completion: /[a-z]/.test(scope.keyword) ? `${scope.keyword} ` : scope.keyword,
      actions: [{ id: 'use', label: `Search ${scope.label.toLowerCase()}`, icon: 'i-lucide-arrow-right', keepOpen: true, run: ctx => ctx.setQuery('', scope.id) }]
    })),
    ...LAUNCHER_SHORTCUTS.map((s, i) => freeze({
      id: `help:shortcut:${i}`,
      providerId: 'help',
      kind: 'help',
      title: s.label,
      badge: s.keys,
      badgeTone: 'muted',
      icon: 'i-lucide-keyboard',
      searchFields: [s.label, s.keys],
      actions: []
    }))
  ]
  return { id: 'help', label: 'Keywords and shortcuts', scope: 'help', scopedOnly: true, weight: 1, order: 0, match: rows }
}

// ------------------------------------------------------------------ recent

const KIND_ICONS: Partial<Record<LauncherResultKind, string>> = {
  station: 'i-lucide-factory',
  controller: 'i-lucide-cpu',
  ticket: 'i-lucide-ticket',
  task: 'i-lucide-list-checks',
  user: 'i-lucide-user',
  inventory: 'i-lucide-package',
  page: 'i-lucide-file',
  command: 'i-lucide-terminal'
}

/** A recent-items row from a frecency entry (only entries with a route are actionable). */
export function recentResult(entry: FrecencyEntry, forget: (key: string) => void): LauncherResult | null {
  if (!entry.route) return null
  return freeze({
    id: `recent:${entry.key}`,
    providerId: 'recent',
    kind: entry.kind as LauncherResultKind,
    title: entry.title,
    subtitle: entry.subtitle,
    icon: entry.icon || KIND_ICONS[entry.kind as LauncherResultKind] || 'i-lucide-history',
    searchFields: [entry.title, entry.subtitle ?? ''].filter(Boolean),
    frecencyKey: entry.key,
    actions: [
      { id: 'open', label: 'Open', icon: 'i-lucide-arrow-right', route: entry.route },
      { id: 'forget', label: 'Remove from recent', icon: 'i-lucide-x', keepOpen: true, run: () => forget(entry.key) }
    ]
  })
}

export function createRecentProvider(): LauncherProvider {
  return {
    id: 'recent',
    label: 'Recent',
    scopedOnly: true,
    weight: 1,
    order: 5,
    match: () => [],
    emptyState: context => context.recent(undefined, 6)
  }
}

// ------------------------------------------------------------------ current page

/** Suggestions for the entity of the page under the launcher ("Open telemetry for L01-OP030"). */
export function pageContextResults(context: LauncherMatchContext): LauncherResult[] {
  let url: URL
  try {
    url = new URL(context.currentRoute || '/', 'http://launcher.local')
  } catch {
    return []
  }
  const path = url.pathname
  const q = (key: string) => (url.searchParams.get(key) || '').trim()
  const results: LauncherResult[] = []
  const add = (id: string, title: string, icon: string, action: Omit<LauncherAction, 'id' | 'label'> & { label?: string }) => {
    results.push(freeze({
      id: `context:${id}`,
      providerId: 'context',
      kind: 'command',
      title,
      icon,
      searchFields: [title],
      actions: [{ id: 'run', label: action.label ?? title, icon: 'i-lucide-arrow-right', ...action }]
    }))
  }

  const ticketing = context.isModuleEnabled('ticketing')
  const telemetry = context.isModuleEnabled('telemetry')

  if (path.startsWith('/dashboard/machines')) {
    // The station's own page (/dashboard/machines/<id>); the pre-page links (?tree= / ?id=) still count.
    const onPage = /^\/dashboard\/machines\/([^/]+)$/.exec(path)
    const machineId = onPage ? decodeURIComponent(onPage[1]!) : (q('tree') || q('id'))
    const name = q('search') || 'this station'
    if (machineId) {
      if (onPage) add('page-link', 'Copy link to this page', 'i-lucide-link', { copy: `${context.origin}${path}` })
      if (telemetry) add('station-telemetry', `Open telemetry for ${name}`, 'i-lucide-activity', { route: telemetryLink({ type: 'machine', machineId, handle: '', controllerId: '' })! })
      if (ticketing) {
        add('station-ticket', `Create ticket for ${name}`, 'i-lucide-circle-plus', { route: createTicketLink({ machineId, machineName: q('search'), handle: '', controllerHostname: '' }) })
        add('station-tickets', `Tickets of ${name}`, 'i-lucide-ticket', { route: ticketsOfStationLink(machineId) })
      }
    }
  } else if (path.startsWith('/dashboard/telemetry') && q('station') && ticketing) {
    add('telemetry-ticket', `Create ticket for station ${q('station')}`, 'i-lucide-circle-plus', { route: createTicketLink({ machineId: q('station'), machineName: '', handle: '', controllerHostname: '' }) })
  } else if (/^\/dashboard\/clients\/[^/]+$/.test(path) || (path.startsWith('/dashboard/clients') && (q('selected') || q('hostname')))) {
    const onPage = /^\/dashboard\/clients\/([^/]+)$/.exec(path)
    const controllerId = onPage ? decodeURIComponent(onPage[1]!) : q('selected')
    const name = q('hostname') || 'this controller'
    if (onPage) add('page-link', 'Copy link to this page', 'i-lucide-link', { copy: `${context.origin}${path}` })
    if (telemetry && controllerId) add('controller-telemetry', `Open telemetry for ${name}`, 'i-lucide-activity', { route: telemetryLink({ type: 'controller', machineId: '', handle: '', controllerId })! })
  } else {
    const ticket = /^\/dashboard\/tickets\/([^/]+)$/.exec(path)
    if (ticket && !['new', 'templates', 'monitor'].includes(ticket[1]!)) {
      const ticketId = decodeURIComponent(ticket[1]!)
      add('ticket-link', 'Copy link to this ticket', 'i-lucide-link', { copy: `${context.origin}${path}` })
      if (context.userName) {
        const userName = context.userName
        add('ticket-assign', 'Assign this ticket to me', 'i-lucide-user-check', {
          run: async (ctx) => {
            try {
              await ctx.request(`/api/tickets/${encodeURIComponent(ticketId)}/reserve`, { method: 'POST', body: { technician: userName } })
              ctx.notify('The ticket is assigned to you.')
            } catch {
              ctx.notify('The ticket could not be assigned.', 'error')
            }
          }
        })
      }
    } else if (/^\/dashboard\/(inventory|users)\/[^/]+$/.test(path) && !path.endsWith('/new')) {
      add('page-link', 'Copy link to this page', 'i-lucide-link', { copy: `${context.origin}${path}` })
    }
  }
  return results
}

export function createPageContextProvider(): LauncherProvider {
  return {
    id: 'context',
    label: 'This page',
    scopedOnly: true,
    // Above recent items in the empty launcher: the page's own entity is the likeliest next step.
    weight: 2,
    order: 1,
    match: () => [],
    emptyState: pageContextResults
  }
}

// ------------------------------------------------------------------ pages from the sidebar

interface NavItemLike {
  title?: string
  link?: string
  icon?: string
  requiredModule?: string
  requiredCapability?: string
  hideWhenUnauthorized?: boolean
  children?: NavItemLike[]
}

/** Pages that have no sidebar entry of their own but are worth jumping to. */
export const EXTRA_LAUNCHER_PAGES: readonly (LauncherPageEntry & { module?: 'ticketing' | 'inventory' | 'telemetry' })[] = [
  { title: 'Ticket monitor', route: '/dashboard/tickets/monitor', icon: 'i-lucide-monitor-dot', section: 'Maintenance', module: 'ticketing' },
  { title: 'New incident ticket', route: '/dashboard/tickets/new', icon: 'i-lucide-circle-plus', section: 'Maintenance', module: 'ticketing' },
  { title: 'Telemetry stream', route: '/dashboard/telemetry/stream', icon: 'i-lucide-radio', section: 'Monitoring', module: 'telemetry' },
  { title: 'Search results', route: '/dashboard/search', icon: 'i-lucide-search', section: 'Navigation' }
]

/**
 * Launcher pages from the sidebar menus, with the sidebar's own visibility rules: a module that is
 * off hides its section and entries; an entry marked `hideWhenUnauthorized` needs its capability.
 */
export function launcherPagesFromNav(
  menus: ReadonlyArray<{ heading?: string; requiredModule?: string; items: readonly NavItemLike[] }>,
  bottom: readonly NavItemLike[],
  rules: { isModuleEnabled: (module: string) => boolean; can: (capability: string) => boolean }
): LauncherPageEntry[] {
  const visible = (item: NavItemLike) =>
    (!item.requiredModule || rules.isModuleEnabled(item.requiredModule)) &&
    !(item.hideWhenUnauthorized && item.requiredCapability && !rules.can(item.requiredCapability))
  const pages: LauncherPageEntry[] = []
  const add = (item: NavItemLike, section?: string) => {
    if (!visible(item)) return
    if (item.link && item.title && item.link.startsWith('/')) pages.push({ title: item.title, route: item.link, icon: item.icon, section })
    for (const child of item.children ?? []) add(child, item.title ?? section)
  }
  for (const menu of menus) {
    if (menu.requiredModule && !rules.isModuleEnabled(menu.requiredModule)) continue
    for (const item of menu.items) add(item, menu.heading)
  }
  for (const item of bottom) add(item)
  for (const extra of EXTRA_LAUNCHER_PAGES) {
    if (extra.module && !rules.isModuleEnabled(extra.module)) continue
    if (!pages.some(p => p.route === extra.route)) pages.push({ title: extra.title, route: extra.route, icon: extra.icon, section: extra.section })
  }
  return pages
}
