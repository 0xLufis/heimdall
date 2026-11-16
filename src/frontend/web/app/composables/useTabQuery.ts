import { computed, type ComputedRef, type WritableComputedRef } from 'vue'
import { useRoute, useRouter } from 'vue-router'

/**
 * The active tab of a detail page, kept in the URL (`?tab=`) so a tab can be linked and survives a
 * reload. The default tab is the URL without the parameter; an unknown value falls back to it.
 * Switching replaces the history entry (Back leaves the page, it does not walk the tabs).
 */
export function useTabQuery<T extends string>(
  tabs: readonly T[] | ComputedRef<readonly T[]> | (() => readonly T[]),
  fallback: T,
  param = 'tab'
): WritableComputedRef<T> {
  const route = useRoute()
  const router = useRouter()
  const allowed = () => (typeof tabs === 'function' ? tabs() : 'value' in tabs ? tabs.value : tabs)

  return computed<T>({
    get() {
      const raw = route.query?.[param]
      const value = Array.isArray(raw) ? raw[0] : raw
      return typeof value === 'string' && (allowed() as readonly string[]).includes(value) ? (value as T) : fallback
    },
    set(next) {
      const query = { ...route.query }
      if (next === fallback) delete query[param]
      else query[param] = next
      router.replace({ query })
    }
  })
}
