import { apiV1 } from '~/utils/apiV1'
import { computed, getCurrentInstance, onMounted, onUnmounted, ref, toValue, watch, type MaybeRefOrGetter } from 'vue'
import { normalizeStationKpi, type StationTelemetryKpi } from '~/composables/useStationTelemetry'
import { useTelemetryStream, type TelemetryStreamTarget } from '~/composables/useTelemetryStream'
import type { MaintenanceEvent } from '~/types/maintenance'

/**
 * Live telemetry of ONE station for its own page: the production KPIs (OEE, throughput, cycle
 * time, quality) and the machine dynamics with their short trends.
 *
 * - KPIs: seeded from `GET /api/v1/analytics/station-kpis` (the station's line when known), then kept
 *   current by `StationTelemetryReceived` hub events of this station only.
 * - Dynamics: `useTelemetryStream`, which narrows the hub subscription to this station
 *   (`subscribeStations`), so the page does not pull the whole fleet's telemetry the way the shared
 *   station store (`useStationTelemetry`) does for fleet views.
 * Values are `null` until reported; nothing is synthesized.
 */
export function useStationLive(target: MaybeRefOrGetter<TelemetryStreamTarget & { lineId?: string | null } | null | undefined>) {
  const resolved = computed(() => toValue(target) || {})
  const stream = useTelemetryStream({ target: () => ({ stationId: resolved.value.stationId, handle: resolved.value.handle }) })

  const kpi = ref<StationTelemetryKpi | null>(null)
  const kpiLoading = ref(false)
  const kpiError = ref<string | null>(null)

  const keys = computed(() => [resolved.value.stationId, resolved.value.handle]
    .map(v => (v || '').trim().toUpperCase()).filter(Boolean))
  const matches = (...candidates: unknown[]) =>
    candidates.some(c => typeof c === 'string' && c.trim() !== '' && keys.value.includes(c.trim().toUpperCase()))

  let generation = 0
  async function loadKpi() {
    if (keys.value.length === 0) return
    const mine = ++generation
    kpiLoading.value = true
    try {
      const lineId = resolved.value.lineId
      const rows = await apiV1<unknown>('/api/v1/analytics/station-kpis', lineId ? { query: { lineId } } : undefined)
      if (mine !== generation) return
      const list = Array.isArray(rows) ? rows : []
      const row = list.find((r: any) => matches(r?.stationId, r?.handle))
      kpi.value = row ? normalizeStationKpi(row, null) : null
      kpiError.value = null
      if (kpi.value) stream.seed(kpi.value)
    } catch (caught) {
      if (mine !== generation) return
      kpiError.value = (caught as any)?.data?.message || (caught as any)?.message || 'Station telemetry unavailable'
    } finally {
      if (mine === generation) kpiLoading.value = false
    }
  }

  /** Hub event -> KPI merge (partial live updates keep what they do not carry). Exported for tests. */
  function handleEvent(ev: MaintenanceEvent) {
    if (ev.type !== 'StationTelemetryReceived') return
    const summary = (ev.summary && typeof ev.summary === 'object' ? ev.summary : null) as Record<string, unknown> | null
    if (!summary || !matches(ev.stationName, summary.stationId, summary.handle)) return
    const merged = normalizeStationKpi({ stationId: resolved.value.stationId || '', ...summary }, kpi.value)
    if (merged) kpi.value = { ...merged, lastTelemetryAt: merged.lastTelemetryAt || new Date().toISOString() }
  }

  let unsubscribe: (() => void) | null = null
  let connecting = 0
  async function connect() {
    if (typeof window === 'undefined' || unsubscribe) return
    const mine = ++connecting
    try {
      const { getMaintenanceService } = await import('~/services/maintenance')
      if (mine !== connecting || unsubscribe) return
      const svc = getMaintenanceService()
      if (svc && typeof svc.subscribeToEvents === 'function') unsubscribe = svc.subscribeToEvents(handleEvent)
    } catch {
      // No hub (tests / SSR): the seeded snapshot stays.
    }
  }
  function disconnect() {
    connecting++
    if (unsubscribe) {
      try { unsubscribe() } catch { /* listener already gone */ }
      unsubscribe = null
    }
  }

  watch(() => keys.value.join('|'), (next, previous) => {
    if (next === previous) return
    kpi.value = null
    if (next) void loadKpi()
  })

  if (getCurrentInstance()) {
    onMounted(() => {
      void connect()
      if (keys.value.length) void loadKpi()
    })
    onUnmounted(disconnect)
  }

  return { kpi, kpiLoading, kpiError, loadKpi, handleEvent, stream }
}
