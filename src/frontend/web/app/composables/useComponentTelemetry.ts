import { apiV1 } from '~/utils/apiV1'
import { ref, watch, onUnmounted, type Ref } from 'vue'
import type { StationComponentTelemetry } from '~/utils/componentTelemetry'
import { asFetchError } from '~/utils/fetchError'

/**
 * Per-component telemetry of one station (`GET /api/v1/machine/{id}/component-telemetry`), refreshed
 * every `intervalMs` while mounted. Per caller (no shared state); `null` until the first answer or
 * when the station has no bindings / is not a backend station.
 */
export function useComponentTelemetry(stationId: Ref<string | null | undefined>, intervalMs = 10_000) {
  const telemetry = ref<StationComponentTelemetry | null>(null)
  const error = ref<string | null>(null)
  let timer: ReturnType<typeof setInterval> | null = null

  const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

  async function refresh() {
    const id = stationId.value
    if (!id || !GUID.test(id)) {
      telemetry.value = null
      return
    }
    try {
      telemetry.value = await apiV1<StationComponentTelemetry>(`machine/${encodeURIComponent(id)}/component-telemetry`)
      error.value = null
    } catch (caught) {
      const err = asFetchError(caught)
      error.value = err?.statusMessage || err?.message || 'Component telemetry unavailable'
    }
  }

  function start() {
    stop()
    void refresh()
    if (typeof window !== 'undefined') timer = setInterval(refresh, intervalMs)
  }

  function stop() {
    if (timer) clearInterval(timer)
    timer = null
  }

  watch(stationId, start, { immediate: true })
  onUnmounted(stop)

  return { telemetry, error, refresh }
}
