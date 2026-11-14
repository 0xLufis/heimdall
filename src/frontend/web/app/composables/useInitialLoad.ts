import { computed, ref } from 'vue'

/**
 * First-load state of a page whose data loads on the client (after mount). The page starts in
 * its loading state on the server and in the hydrating client alike, so the server HTML carries the
 * skeleton and hydration matches; the skeleton gives way once the first load settles (success or
 * failure, so an error or empty state still shows) or as soon as data is already there (a revisit
 * with cached state). Later reloads keep the content on screen with their own refresh indicators.
 */
export function useInitialLoad(hasData: () => boolean = () => false) {
  const settled = ref(false)
  const showSkeleton = computed(() => !settled.value && !hasData())

  async function track<T>(work: Promise<T> | (() => Promise<T>)): Promise<T> {
    try {
      return await (typeof work === 'function' ? work() : work)
    } finally {
      settled.value = true
    }
  }

  function markSettled() {
    settled.value = true
  }

  return { settled, showSkeleton, track, markSettled }
}
