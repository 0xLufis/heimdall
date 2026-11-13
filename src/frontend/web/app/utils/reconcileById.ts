import { toRaw } from 'vue'

/**
 * Merges a freshly fetched list into the list on screen instead of replacing it.
 *
 * A poll that assigns a new array of new objects re-renders every row, though usually nothing or a
 * single field changed. Here every item that is still present keeps its object, and only the
 * top-level fields whose value changed are written to it, so with reactive items only the rows
 * that really changed re-render. Nested values (objects, arrays) are compared by content and
 * replaced as a whole when they differ.
 *
 * Returns `current` itself when the ids and their order are unchanged (the array is not touched,
 * nothing that depends on it re-runs), otherwise a new array of the kept and the new items in the
 * order of `next`.
 */
export function reconcileById<T extends { id?: unknown }>(current: T[], next: T[]): T[] {
  const byId = new Map<unknown, T>()
  for (const item of current) {
    if (item && item.id != null) byId.set(item.id, item)
  }

  let sameOrder = current.length === next.length
  const result: T[] = new Array(next.length)
  for (let i = 0; i < next.length; i++) {
    const incoming = next[i] as T
    const existing = incoming && incoming.id != null ? byId.get(incoming.id) : undefined
    if (existing && existing !== incoming) {
      patchFields(existing, incoming)
      result[i] = existing
    } else {
      result[i] = incoming
    }
    if (result[i] !== current[i]) sameOrder = false
  }
  return sameOrder ? current : result
}

function patchFields<T extends object>(target: T, source: T): void {
  // Compared on the raw object (reading a large nested value through a reactive proxy is several
  // times slower and tracks nothing useful here); written through `target`, so a reactive item
  // triggers the effects that read the changed field.
  const t = target as Record<string, unknown>
  const raw = toRaw(target) as Record<string, unknown>
  const s = source as Record<string, unknown>
  for (const key of Object.keys(s)) {
    if (!sameValue(raw[key], s[key])) t[key] = s[key]
  }
  for (const key of Object.keys(raw)) {
    if (!(key in s)) delete t[key]
  }
}

function sameValue(a: unknown, b: unknown): boolean {
  if (Object.is(a, b)) return true
  if (a === null || b === null || typeof a !== 'object' || typeof b !== 'object') return false
  if (a instanceof Date || b instanceof Date) {
    return a instanceof Date && b instanceof Date && a.getTime() === b.getTime()
  }
  try {
    return JSON.stringify(a) === JSON.stringify(b)
  } catch {
    return false // cyclic: treat as changed
  }
}
