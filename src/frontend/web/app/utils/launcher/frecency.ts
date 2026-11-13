/**
 * Per-user frecency of launcher results (Vue-free, unit-tested; the BFF reuses the normaliser).
 *
 * Every time a result is acted on, its entry's use count goes up and its last-use time is set.
 * The frecency of an entry is the recency weight of its last use (Firefox-style buckets) times
 * the logarithm of its use count, so a result picked often and lately rises above one picked
 * once long ago. Entries carry enough to render the "Recent" rows (title, route, icon) without a
 * request. The list is stored per user (`auth.user_preference`, key `launcher-frecency`) and
 * mirrored in localStorage as a fallback.
 */

export interface FrecencyEntry {
  /** `<kind>:<id>`, e.g. `ticket:2f1c...`, `page:/dashboard/map`, `command:toggle-theme`. */
  key: string
  kind: string
  title: string
  subtitle?: string
  /** In-app route the entry opens (always starts with `/`). */
  route?: string
  icon?: string
  count: number
  /** Epoch milliseconds of the last use. */
  lastUsed: number
}

export const MAX_FRECENCY_ENTRIES = 50
/** Stored document limit; the BFF store refuses larger ones (`MAX_PREFERENCE_BYTES`). */
export const MAX_FRECENCY_BYTES = 30_000
const MAX_COUNT = 1000
const MAX_TITLE = 120
const MAX_SUBTITLE = 100
const MAX_ROUTE = 200
const MAX_ICON = 60
const KEY_PATTERN = /^[a-z][a-z-]{0,30}:\S{1,200}$/
const DAY_MS = 86_400_000

/** Recency weight of a last use `ageMs` ago. */
export function recencyWeight(ageMs: number): number {
  const days = ageMs / DAY_MS
  if (days <= 4) return 100
  if (days <= 14) return 70
  if (days <= 31) return 50
  if (days <= 90) return 30
  return 10
}

export function frecencyScore(entry: Pick<FrecencyEntry, 'count' | 'lastUsed'>, now: number = Date.now()): number {
  return recencyWeight(Math.max(0, now - entry.lastUsed)) * Math.log2(1 + Math.max(0, entry.count))
}

/** Boost in [0, 1] of every key: its frecency relative to the user's highest one. */
export function frecencyBoosts(entries: readonly FrecencyEntry[], now: number = Date.now()): Map<string, number> {
  const scores = entries.map(e => [e.key, frecencyScore(e, now)] as const)
  const max = scores.reduce((m, [, s]) => Math.max(m, s), 0)
  const boosts = new Map<string, number>()
  if (max <= 0) return boosts
  for (const [key, score] of scores) boosts.set(key, score / max)
  return boosts
}

/** Entries by last use, newest first (optionally of one kind). */
export function recentEntries(entries: readonly FrecencyEntry[], kind?: string, limit = 8): FrecencyEntry[] {
  return entries
    .filter(e => !kind || e.kind === kind)
    .slice()
    .sort((a, b) => b.lastUsed - a.lastUsed)
    .slice(0, limit)
}

/** Keeps the entries with the highest frecency, at most `max`. */
function prune(entries: FrecencyEntry[], now: number, max = MAX_FRECENCY_ENTRIES): FrecencyEntry[] {
  if (entries.length <= max) return entries
  return entries
    .map(e => ({ e, s: frecencyScore(e, now) }))
    .sort((a, b) => b.s - a.s || b.e.lastUsed - a.e.lastUsed)
    .slice(0, max)
    .map(x => x.e)
}

export interface FrecencyUse {
  key: string
  kind: string
  title: string
  subtitle?: string
  route?: string
  icon?: string
}

/** The list after one use of `use` (new entry or count + 1), pruned. Does not mutate `entries`. */
export function recordFrecencyUse(entries: readonly FrecencyEntry[], use: FrecencyUse, now: number = Date.now()): FrecencyEntry[] {
  const clean = normalizeFrecencyEntry({ ...use, count: 1, lastUsed: now })
  if (!clean) return [...entries]
  const existing = entries.find(e => e.key === clean.key)
  const next = existing
    ? entries.map(e => (e.key === clean.key ? { ...clean, count: Math.min(MAX_COUNT, e.count + 1) } : e))
    : [...entries, clean]
  return prune(next, now)
}

export function forgetFrecencyEntry(entries: readonly FrecencyEntry[], key: string): FrecencyEntry[] {
  return entries.filter(e => e.key !== key)
}

const str = (value: unknown, max: number): string | undefined => {
  if (typeof value !== 'string') return undefined
  const trimmed = value.trim()
  return trimmed ? trimmed.slice(0, max) : undefined
}

/** One entry from untrusted input (request body, localStorage), or null when unusable. */
export function normalizeFrecencyEntry(raw: unknown): FrecencyEntry | null {
  if (!raw || typeof raw !== 'object') return null
  const r = raw as Record<string, unknown>
  const key = typeof r.key === 'string' ? r.key.trim() : ''
  if (!KEY_PATTERN.test(key)) return null
  const title = str(r.title, MAX_TITLE)
  if (!title) return null
  const route = str(r.route, MAX_ROUTE)
  const count = Number(r.count)
  const lastUsed = Number(r.lastUsed)
  if (!Number.isFinite(lastUsed) || lastUsed <= 0) return null
  const entry: FrecencyEntry = {
    key,
    kind: key.slice(0, key.indexOf(':')),
    title,
    count: Number.isFinite(count) ? Math.min(MAX_COUNT, Math.max(1, Math.round(count))) : 1,
    lastUsed: Math.round(lastUsed)
  }
  const subtitle = str(r.subtitle, MAX_SUBTITLE)
  if (subtitle) entry.subtitle = subtitle
  // Only in-app paths: a stored route must never become an external or script link.
  if (route && route.startsWith('/') && !route.startsWith('//')) entry.route = route
  const icon = str(r.icon, MAX_ICON)
  if (icon && /^i-[a-z0-9-]+$/.test(icon)) entry.icon = icon
  return entry
}

/** A stored list from untrusted input: valid entries, unique keys, pruned, within the byte limit. */
export function normalizeFrecencyEntries(raw: unknown, now: number = Date.now()): FrecencyEntry[] {
  if (!Array.isArray(raw)) return []
  const byKey = new Map<string, FrecencyEntry>()
  for (const item of raw) {
    const entry = normalizeFrecencyEntry(item)
    if (!entry) continue
    const existing = byKey.get(entry.key)
    if (!existing || existing.lastUsed < entry.lastUsed) byKey.set(entry.key, entry)
  }
  let list = prune([...byKey.values()], now)
  while (list.length > 0 && JSON.stringify(list).length > MAX_FRECENCY_BYTES) {
    list = prune(list, now, list.length - 1)
  }
  return list
}

/** Union of two lists (server and local copy): per key the higher count and the later use. */
export function mergeFrecencyEntries(a: readonly FrecencyEntry[], b: readonly FrecencyEntry[], now: number = Date.now()): FrecencyEntry[] {
  const byKey = new Map<string, FrecencyEntry>()
  for (const entry of [...a, ...b]) {
    const existing = byKey.get(entry.key)
    if (!existing) {
      byKey.set(entry.key, entry)
      continue
    }
    const newer = existing.lastUsed >= entry.lastUsed ? existing : entry
    byKey.set(entry.key, { ...newer, count: Math.max(existing.count, entry.count), lastUsed: Math.max(existing.lastUsed, entry.lastUsed) })
  }
  return normalizeFrecencyEntries([...byKey.values()], now)
}
