import { onMounted, onUnmounted, ref, shallowRef } from 'vue'
import type { DashboardSummaryResponse } from '~/types/dashboard'
import { useInitialLoad } from '~/composables/useInitialLoad'

/** Refresh period of the dashboard (tickets, controllers and spares change on the minute scale). */
export const OPS_DASHBOARD_REFRESH_MS = 20_000

/**
 * The operations dashboard's data (`GET /api/dashboard/summary`), loaded after mount and refreshed every
 * 20 s while the page is visible. `showSkeleton` covers the server render and the first load; a failed
 * refresh keeps the last data on screen and sets `error`.
 */
export function useOpsDashboard() {
  const summary = shallowRef<DashboardSummaryResponse | null>(null)
  const error = ref<string | null>(null)
  const refreshing = ref(false)
  const { showSkeleton, track } = useInitialLoad(() => summary.value !== null)
  let timer: ReturnType<typeof setInterval> | null = null

  async function refresh() {
    if (refreshing.value) return
    refreshing.value = true
    try {
      summary.value = await $fetch<DashboardSummaryResponse>('/api/dashboard/summary')
      error.value = null
    } catch (caught) {
      error.value = (caught as { statusMessage?: string })?.statusMessage || 'The dashboard could not be loaded.'
    } finally {
      refreshing.value = false
    }
  }

  const onVisibility = () => {
    if (document.visibilityState === 'visible') void refresh()
  }

  onMounted(() => {
    void track(refresh())
    timer = setInterval(() => {
      if (document.visibilityState === 'visible') void refresh()
    }, OPS_DASHBOARD_REFRESH_MS)
    document.addEventListener('visibilitychange', onVisibility)
  })

  onUnmounted(() => {
    if (timer) clearInterval(timer)
    document.removeEventListener('visibilitychange', onVisibility)
  })

  return { summary, error, refreshing, showSkeleton, refresh }
}
