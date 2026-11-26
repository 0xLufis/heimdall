import { isChunkLoadError } from '~/utils/connectivity'
import { markPageUnavailableOffline, useConnectivity } from '~/composables/useConnectivity'

/**
 * A navigation whose page code cannot be loaded (UI review r10: offline, a click on a ticket row did nothing and only
 * the console said "Failed to fetch dynamically imported module"). Online, Nuxt's own chunk-reload plugin reloads the
 * app at the target. Offline that reload cannot work, so the connectivity banner says the page is not available
 * offline instead; a later successful navigation clears it.
 */
export default defineNuxtPlugin(() => {
  const router = useRouter()
  const { unavailablePath } = useConnectivity()
  router.onError((error, to) => {
    if (!isChunkLoadError(error)) return
    if (typeof navigator !== 'undefined' && !navigator.onLine) markPageUnavailableOffline(to.fullPath)
  })
  router.afterEach((_to, _from, failure) => {
    if (!failure) unavailablePath.value = null
  })
})
