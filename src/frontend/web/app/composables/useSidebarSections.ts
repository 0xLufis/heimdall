import { onMounted, ref, watch } from 'vue'
import type { NavMenuItems } from '~/types/nav'

/** localStorage key of the ids of the sidebar sections the user collapsed. */
export const SIDEBAR_SECTIONS_STORAGE_KEY = 'heimdall:sidebar:collapsed-sections'

type StorageLike = Pick<Storage, 'getItem' | 'setItem'>

function defaultStorage(): StorageLike | undefined {
  try {
    return typeof window !== 'undefined' ? window.localStorage : undefined
  } catch {
    // Access itself throws when site data is blocked.
    return undefined
  }
}

/** Collapsed section ids from their stored form; anything malformed reads as "none collapsed". */
export function parseCollapsedSections(raw: string | null | undefined): string[] {
  if (!raw) return []
  try {
    const value: unknown = JSON.parse(raw)
    return Array.isArray(value) ? value.filter((id): id is string => typeof id === 'string') : []
  } catch {
    return []
  }
}

export function readCollapsedSections(storage: StorageLike | undefined = defaultStorage()): Set<string> {
  try {
    return new Set(parseCollapsedSections(storage?.getItem(SIDEBAR_SECTIONS_STORAGE_KEY)))
  } catch {
    return new Set()
  }
}

export function writeCollapsedSections(ids: Iterable<string>, storage: StorageLike | undefined = defaultStorage()): void {
  try {
    storage?.setItem(SIDEBAR_SECTIONS_STORAGE_KEY, JSON.stringify([...ids].sort()))
  } catch {
    // Full or blocked storage: the state just does not survive a reload.
  }
}

/**
 * Whether a route belongs to one of a section's entries: the entry itself or a page below it.
 * `/dashboard` owns only itself (and its `/dashboard/overview` alias), not every dashboard page.
 */
export function sectionContainsPath(items: NavMenuItems, path: string): boolean {
  const normalized = path.length > 1 ? path.replace(/\/+$/, '') : path
  return items.some((item) => {
    const link = 'link' in item ? item.link : undefined
    if (!link || !link.startsWith('/')) return false
    if (link === '/dashboard') return normalized === '/dashboard' || normalized === '/dashboard/overview'
    return normalized === link || normalized.startsWith(`${link}/`)
  })
}

/**
 * Collapse state of the sidebar sections. Every section renders open on the server and in the
 * first client render (no hydration mismatch); the stored state applies once mounted. A section
 * holding the current page is expanded again when navigated into, so the active entry stays visible.
 */
export function useSidebarSections(options: {
  sections: () => ReadonlyArray<{ id: string; items: NavMenuItems }>
  currentPath: () => string | undefined
  storage?: () => StorageLike | undefined
}) {
  const collapsed = ref<Set<string>>(new Set())
  const storage = () => (options.storage ? options.storage() : defaultStorage())

  function revealActive(path: string | undefined) {
    if (!path) return
    const owning = options.sections().find(s => collapsed.value.has(s.id) && sectionContainsPath(s.items, path))
    if (!owning) return
    const next = new Set(collapsed.value)
    next.delete(owning.id)
    collapsed.value = next
  }

  function isSectionOpen(id: string): boolean {
    return !collapsed.value.has(id)
  }

  function setSectionOpen(id: string, open: boolean) {
    const next = new Set(collapsed.value)
    if (open) next.delete(id)
    else next.add(id)
    collapsed.value = next
    writeCollapsedSections(next, storage())
  }

  onMounted(() => {
    collapsed.value = readCollapsedSections(storage())
    revealActive(options.currentPath())
  })
  watch(() => options.currentPath(), path => revealActive(path))

  return { collapsed, isSectionOpen, setSectionOpen }
}

/**
 * The sidebar entry a route belongs to: the entry with that exact path, else the longest entry the
 * path lies below (`/dashboard/machines/<id>` -> Machines, `/dashboard/tickets/templates` -> its
 * own entry, not Tickets). `/dashboard` owns only itself and its `/dashboard/overview` alias.
 */
export function activeNavLink(links: readonly (string | undefined)[], path: string | undefined): string | null {
  if (!path) return null
  const normalized = (path.length > 1 ? path.replace(/\/+$/, '') : path).split(/[?#]/)[0] || '/'
  let best: string | null = null
  for (const link of links) {
    if (!link || !link.startsWith('/')) continue
    const matches = link === '/dashboard'
      ? normalized === '/dashboard' || normalized === '/dashboard/overview'
      : normalized === link || normalized.startsWith(`${link}/`)
    if (matches && (!best || link.length > best.length)) best = link
  }
  return best
}

/** Every link of a menu (sections, their entries and child entries), for `activeNavLink`. */
export function collectNavLinks(...menus: ReadonlyArray<ReadonlyArray<{ items?: NavMenuItems } | NavMenuItems[number]>>): string[] {
  const links: string[] = []
  const visit = (item: any) => {
    if (!item) return
    if (typeof item.link === 'string') links.push(item.link)
    for (const child of item.children ?? item.items ?? []) visit(child)
  }
  for (const menu of menus) for (const entry of menu) visit(entry)
  return links
}
