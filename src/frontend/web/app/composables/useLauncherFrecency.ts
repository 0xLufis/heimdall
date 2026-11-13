import { shallowRef } from 'vue'
import type { LauncherResult, LauncherResultKind } from '~/types/launcher'
import {
  forgetFrecencyEntry, frecencyBoosts, mergeFrecencyEntries, normalizeFrecencyEntries, recentEntries,
  recordFrecencyUse, type FrecencyEntry
} from '~/utils/launcher/frecency'
import { recentResult } from '~/utils/launcher/localProviders'

/**
 * The signed-in user's launcher frecency: which results they pick, how often and how lately.
 *
 * Stored per user by the BFF (`/api/user/preferences/launcher-frecency`, table
 * `auth.user_preference`) and mirrored in localStorage, which is also the fallback when the
 * preference cannot be read or written (no session, no database). The server copy and the local
 * one are merged on load. Saving to the server is debounced, so a burst of picks is one request.
 *
 * Module-level on purpose: one store per tab, shared by the launcher and the results page.
 */

const PREFERENCE_URL = '/api/user/preferences/launcher-frecency'
const STORAGE_KEY = 'heimdall:launcher:frecency'
const SAVE_DELAY_MS = 1500

const entries = shallowRef<FrecencyEntry[]>([])
let boosts = new Map<string, number>()
let loadPromise: Promise<void> | null = null
let saveTimer: ReturnType<typeof setTimeout> | null = null

const storage = (): Storage | null => {
  try {
    return typeof window !== 'undefined' && window.localStorage ? window.localStorage : null
  } catch {
    return null
  }
}

function readLocal(): FrecencyEntry[] {
  try {
    const raw = storage()?.getItem(STORAGE_KEY)
    return raw ? normalizeFrecencyEntries(JSON.parse(raw)) : []
  } catch {
    return []
  }
}

function writeLocal(list: FrecencyEntry[]) {
  try {
    storage()?.setItem(STORAGE_KEY, JSON.stringify(list))
  } catch {
    // Best effort (private mode, quota).
  }
}

function set(list: FrecencyEntry[]) {
  entries.value = list
  boosts = frecencyBoosts(list)
}

function scheduleSave() {
  if (saveTimer) clearTimeout(saveTimer)
  saveTimer = setTimeout(() => {
    saveTimer = null
    $fetch(PREFERENCE_URL, { method: 'PUT', body: { entries: entries.value } }).catch(() => {
      // Kept in localStorage; the next successful save carries it to the server.
    })
  }, SAVE_DELAY_MS)
}

function forget(key: string) {
  set(forgetFrecencyEntry(entries.value, key))
  writeLocal(entries.value)
  scheduleSave()
}

export function useLauncherFrecency() {
  /** Loads the local copy at once and merges the server copy in (once per tab). */
  const load = (): Promise<void> => {
    if (loadPromise) return loadPromise
    set(readLocal())
    loadPromise = $fetch<{ entries?: unknown }>(PREFERENCE_URL)
      .then((res) => {
        set(mergeFrecencyEntries(normalizeFrecencyEntries(res?.entries), entries.value))
        writeLocal(entries.value)
      })
      .catch(() => {
        // Not signed in or no database: the local copy is all there is.
      })
    return loadPromise
  }

  /** Counts a pick of `result` (results without a frecency key are transient and not kept). */
  const record = (result: LauncherResult) => {
    if (!result.frecencyKey) return
    const route = result.actions.find(a => a.route && !a.newTab)?.route
    set(recordFrecencyUse(entries.value, {
      key: result.frecencyKey,
      kind: result.frecencyKey.slice(0, result.frecencyKey.indexOf(':')),
      title: result.title,
      subtitle: result.subtitle,
      route,
      icon: result.icon
    }))
    writeLocal(entries.value)
    scheduleSave()
  }

  const boost = (key: string) => boosts.get(key) ?? 0

  const recent = (kind?: LauncherResultKind, limit?: number): LauncherResult[] =>
    recentEntries(entries.value, kind, limit)
      .map(entry => recentResult(entry, forget))
      .filter((r): r is LauncherResult => !!r)

  return { entries, load, record, forget, boost, recent }
}
