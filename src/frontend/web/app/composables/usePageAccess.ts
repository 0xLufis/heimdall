import { computed, watch, type ComputedRef, type Ref } from 'vue'
import { useMounted } from '@vueuse/core'
import { useAuthSession } from '~/composables/useAuthSession'

/**
 * Access decision of an administration page, made in the browser so that a role without the right
 * sees a notice instead of a page whose every request answers 403.
 *
 * The session role is not known in the server render nor while hydrating, so the decision waits for
 * mount and the client session (`accessKnown`); until then the page keeps its skeletons. `onAllowed`
 * runs once, when the decision is known and positive: put the page's first load there.
 */
export function usePageAccess(allowed: Ref<boolean> | ComputedRef<boolean>, onAllowed?: () => void) {
  const mounted = useMounted()
  const { isAuthenticated } = useAuthSession()
  const accessKnown = computed(() => mounted.value && isAuthenticated.value)
  const denied = computed(() => accessKnown.value && !allowed.value)

  if (onAllowed) {
    const stop = watch(accessKnown, (known) => {
      if (!known) return
      if (allowed.value) onAllowed()
      queueMicrotask(() => stop())
    }, { immediate: true })
  }

  return { accessKnown, denied }
}
