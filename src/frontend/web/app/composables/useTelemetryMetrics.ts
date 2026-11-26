import { ref, computed } from 'vue'
import type { UserTelemetryMetric, CreateTelemetryMetricInput } from '~/types/telemetryMetrics'
import { fetchErrorMessage, fetchErrorStatus } from '~/utils/fetchError'

/** Shown when a metric change was refused because the list changed since it was loaded (412 `ConcurrencyConflict`). */
export const METRIC_LIST_CHANGED_MESSAGE = 'Someone else changed the metric list since it was loaded. It has been reloaded: check it and apply your change again.'

/** The message for a failed metric save or delete: the list-changed notice for a 412, else the server's message. */
export function metricChangeErrorMessage(caught: unknown, fallback: string): string {
  return fetchErrorStatus(caught) === 412 ? METRIC_LIST_CHANGED_MESSAGE : fetchErrorMessage(caught, fallback)
}

// Default fallback catalog if network is unavailable
const defaultBuiltinMetrics: UserTelemetryMetric[] = [
  {
    id: 'met-oee',
    key: 'oee_percentage',
    name: 'Overall Equipment Effectiveness (OEE)',
    description: 'Composite manufacturing index combining Availability, Performance, and Quality',
    unit: '%',
    category: 'cycle',
    sourceType: 'SystemCim',
    pathOrSymbol: 'Plant.Station.KPI.OeePercentage',
    nominalValue: 88.5,
    upperTolerance: 98.0,
    lowerTolerance: 75.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-yield',
    key: 'production_yield_pct',
    name: 'First Pass Quality Yield',
    description: 'Percentage of conforming parts produced on first pass without rework or scrap',
    unit: '%',
    category: 'cycle',
    sourceType: 'BeckhoffEtherCat',
    pathOrSymbol: 'Plant.Station.KPI.FirstPassYield',
    nominalValue: 99.2,
    upperTolerance: 100.0,
    lowerTolerance: 95.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-parts-hour',
    key: 'parts_per_hour',
    name: 'Production Throughput (Parts / Hour)',
    description: 'Real-time station output cadence expressed in parts completed per operating hour',
    unit: 'pcs/h',
    category: 'cycle',
    sourceType: 'BeckhoffAds',
    pathOrSymbol: 'Plant.Station.Throughput.PartsPerHour',
    nominalValue: 145.0,
    upperTolerance: 180.0,
    lowerTolerance: 110.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-avail',
    key: 'station_availability_pct',
    name: 'Operational Availability',
    description: 'Ratio of actual operating time to scheduled production time',
    unit: '%',
    category: 'cycle',
    sourceType: 'SystemCim',
    pathOrSymbol: 'Plant.Station.KPI.Availability',
    nominalValue: 96.5,
    upperTolerance: 99.5,
    lowerTolerance: 85.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-cycle-time',
    key: 'cycle_time',
    name: 'Cycle Time Deviation',
    description: 'Actual operating station cycle duration compared to engineered tact time',
    unit: 'ms',
    category: 'cycle',
    sourceType: 'BeckhoffAds',
    pathOrSymbol: 'MAIN.fbStation.nActualCycleTime',
    nominalValue: 1200.0,
    upperTolerance: 1280.0,
    lowerTolerance: 1120.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-jitter',
    key: 'cycle_jitter_us',
    name: 'Real-Time Soft-PLC Task Jitter',
    description: 'Cyclic task scheduling jitter measured across TwinCAT real-time kernel cores',
    unit: 'μs',
    category: 'jitter',
    sourceType: 'BeckhoffAds',
    pathOrSymbol: 'TwinCAT_System.TaskInfo.CycleJitter',
    nominalValue: 14.5,
    upperTolerance: 45.0,
    lowerTolerance: 2.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-temp',
    key: 'motor_temp_c',
    name: 'Spindle / Motor Temperature Drift',
    description: 'Core winding and bearing thermal feedback from integrated PT100/KTY sensors',
    unit: '°C',
    category: 'thermal',
    sourceType: 'BeckhoffAds',
    pathOrSymbol: 'Axis1.stDriveState.fMotorTemp',
    nominalValue: 48.5,
    upperTolerance: 65.0,
    lowerTolerance: 25.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-vib',
    key: 'vibration_rms_mms',
    name: 'Spindle Vibration Velocity RMS',
    description: 'Mechanical vibration velocity RMS indicating kinematic wear or unbalance',
    unit: 'mm/s',
    category: 'vibration',
    sourceType: 'BeckhoffEtherCat',
    pathOrSymbol: 'IO.Terminal_EL3632.VibRMS',
    nominalValue: 1.45,
    upperTolerance: 2.80,
    lowerTolerance: 0.50,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-cpu',
    key: 'cpu_usage_pct',
    name: 'IPC Host CPU Utilization',
    description: 'Aggregated core processing workload across all physical cores',
    unit: '%',
    category: 'resources',
    sourceType: 'SystemCim',
    pathOrSymbol: 'Win32_PerfFormattedData_PerfOS_Processor.PercentProcessorTime',
    nominalValue: 42.0,
    upperTolerance: 85.0,
    lowerTolerance: 10.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-ram',
    key: 'ram_usage_pct',
    name: 'IPC System Memory Load',
    description: 'Physical RAM active allocation percentage',
    unit: '%',
    category: 'resources',
    sourceType: 'SystemCim',
    pathOrSymbol: 'Win32_OperatingSystem.FreePhysicalMemory',
    nominalValue: 58.4,
    upperTolerance: 90.0,
    lowerTolerance: 20.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-pneu',
    key: 'pneumatic_pressure_bar',
    name: 'Pneumatic Header Line Pressure',
    description: 'Factory floor main pneumatic supply pressure monitored at valve terminal',
    unit: 'bar',
    category: 'pneumatics',
    sourceType: 'OpcUaSubscription',
    pathOrSymbol: 'ns=2;s=Pneumatics.PressureSensor.ActualBar',
    nominalValue: 6.3,
    upperTolerance: 7.5,
    lowerTolerance: 5.4,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  },
  {
    id: 'met-fb',
    key: 'fieldbus_error_rate',
    name: 'Fieldbus Frame Loss & CRC Errors',
    description: 'EtherCAT or PROFINET frame corruption and cyclic packet drop frequency',
    unit: 'err/min',
    category: 'fieldbus',
    sourceType: 'BeckhoffEtherCat',
    pathOrSymbol: 'Master0.Port0.CrcErrorsPerMin',
    nominalValue: 0.2,
    upperTolerance: 2.0,
    lowerTolerance: 0.0,
    isUserDefined: false,
    createdAt: '2026-01-01T00:00:00.000Z'
  }
]

const globalMetrics = ref<UserTelemetryMetric[]>(defaultBuiltinMetrics)
const isMetricsLoading = ref(false)
/** The version (`ETag`) of the organisation's list as last loaded or saved; sent as `If-Match` with every change. */
const metricsVersion = ref<string | null>(null)
/** ofetch hook keeping {@link metricsVersion} current from a successful answer. */
const rememberVersion = ({ response }: { response: Response }) => {
  const etag = response.ok ? response.headers.get('etag') : null
  if (etag) metricsVersion.value = etag
}
const ifMatch = () => (metricsVersion.value ? { 'If-Match': metricsVersion.value } : undefined)

export const useTelemetryMetrics = () => {
  const metrics = globalMetrics
  const isLoading = isMetricsLoading

  const userDefinedMetrics = computed(() => {
    return metrics.value.filter(m => m.isUserDefined)
  })

  const builtinMetrics = computed(() => {
    return metrics.value.filter(m => !m.isUserDefined)
  })

  const fetchMetrics = async () => {
    isLoading.value = true
    try {
      const data = await $fetch<UserTelemetryMetric[]>('/api/telemetry/metrics', { onResponse: rememberVersion })
      if (Array.isArray(data) && data.length > 0) {
        metrics.value = data
      }
    } catch {
      // Retain in-memory defaults if API unavailable
    } finally {
      isLoading.value = false
    }
  }

  /** Runs a change; on 412 (the list changed since it was loaded) reloads the list, then rethrows. */
  async function reloadOnConflict<T>(change: () => Promise<T>): Promise<T> {
    try {
      return await change()
    } catch (err) {
      if (fetchErrorStatus(err) === 412) await fetchMetrics()
      throw err
    }
  }

  const createCustomMetric = async (input: CreateTelemetryMetricInput): Promise<UserTelemetryMetric> => {
    const sanitizedKey = input.key.trim().toLowerCase().replace(/[^a-z0-9_]/g, '_')
    const payload: Partial<UserTelemetryMetric> = {
      ...input,
      key: sanitizedKey,
      sourceType: input.sourceType || 'SystemCim',
      isUserDefined: true
    }

    // Stored by the backend for the organisation; a refusal or failure is thrown (no local-only metric). The list
    // version goes along: a list someone else changed meanwhile is reloaded, and the 412 thrown, never overwritten.
    const res = await reloadOnConflict(() => $fetch<{ success: boolean; metric: UserTelemetryMetric }>('/api/telemetry/metrics', {
      method: 'POST',
      body: payload,
      headers: ifMatch(),
      onResponse: rememberVersion
    }))
    const idx = metrics.value.findIndex(m => m.key === res.metric.key)
    if (idx !== -1) {
      metrics.value[idx] = res.metric
    } else {
      metrics.value.push(res.metric)
    }
    return res.metric
  }

  const deleteCustomMetric = async (key: string): Promise<boolean> => {
    // Removed from the list only once the backend removed it; a failure (or a 412 after a reload) is thrown.
    await reloadOnConflict(() => $fetch<{ success: boolean }>('/api/telemetry/metrics', {
      method: 'DELETE',
      query: { key },
      headers: ifMatch(),
      onResponse: rememberVersion
    }))
    metrics.value = metrics.value.filter(m => m.key !== key)
    return true
  }

  const catalogItems = ref<import('~/types/telemetryMetrics').TelemetryDataPointCatalogItem[]>([])
  const isCatalogLoading = ref(false)

  const fetchCatalog = async (filters?: { q?: string; category?: string; dataType?: string; controllerId?: string }) => {
    isCatalogLoading.value = true
    try {
      const res = await $fetch<{ total: number; items: import('~/types/telemetryMetrics').TelemetryDataPointCatalogItem[] }>('/api/telemetry/catalog', {
        query: filters
      })
      if (res && Array.isArray(res.items)) {
        catalogItems.value = res.items
      }
    } catch {
      // Fallback from builtin metrics
      catalogItems.value = metrics.value.map(m => ({
        id: m.id,
        key: m.key,
        name: m.name,
        description: m.description || '',
        category: m.category,
        dataType: m.dataType || 'Float',
        unit: m.unit,
        updateFrequencyMs: m.updateFrequencyMs || 100,
        sourceType: m.sourceType,
        pathOrSymbol: m.pathOrSymbol || '',
        activeControllers: m.activeControllers || [],
        nominalValue: m.nominalValue,
        upperTolerance: m.upperTolerance,
        lowerTolerance: m.lowerTolerance
      }))
    } finally {
      isCatalogLoading.value = false
    }
  }

  const getMetricByKey = (key: string): UserTelemetryMetric | undefined => {
    const lowerKey = key.toLowerCase()
    return metrics.value.find(m => m.key.toLowerCase() === lowerKey)
  }

  const PINNED_STORAGE_KEY = 'heimdall_pinned_telemetry_widgets'
  type PinnedWidget = import('~/types/telemetryMetrics').PinnedTelemetryWidget

  /** The pins of this browser; entries that are not pins (hand-edited, older shapes without an id) are left out. */
  const getPinnedWidgets = (): PinnedWidget[] => {
    if (typeof window === 'undefined') return []
    try {
      const raw = localStorage.getItem(PINNED_STORAGE_KEY)
      const parsed: unknown = raw ? JSON.parse(raw) : []
      if (!Array.isArray(parsed)) return []
      const text = (v: unknown) => (typeof v === 'string' ? v : '')
      return parsed
        .filter((w): w is Record<string, unknown> => !!w && typeof w === 'object' && !!text((w as any).machineId) && !!text((w as any).metricKey))
        .map(w => ({
          id: text(w.id) || `pin-${text(w.machineId)}-${text(w.metricKey)}`,
          machineId: text(w.machineId),
          machineName: text(w.machineName) || text(w.machineId),
          metricKey: text(w.metricKey),
          metricName: text(w.metricName) || text(w.metricKey),
          unit: text(w.unit),
          pinnedAt: text(w.pinnedAt)
        }))
    } catch {
      return []
    }
  }

  const pinnedWidgetId = (machineId: string, metricKey: string) => `pin-${machineId}-${metricKey}`

  const savePinned = (widgets: PinnedWidget[]): boolean => {
    try {
      localStorage.setItem(PINNED_STORAGE_KEY, JSON.stringify(widgets))
    } catch {
      return false // storage unavailable (private mode, quota): nothing pinned
    }
    window.dispatchEvent(new CustomEvent('heimdall:pinned-telemetry-changed'))
    return true
  }

  /** Pins a station measurement to the overview (again: moves nothing, refreshes its names). */
  const pinToOverview = (widget: {
    machineId: string
    machineName: string
    metricKey: string
    metricName: string
    unit: string
  }): boolean => {
    if (typeof window === 'undefined') return false
    const existing = getPinnedWidgets()
    const id = pinnedWidgetId(widget.machineId, widget.metricKey)
    const idx = existing.findIndex(w => w.id === id)
    const newWidget: PinnedWidget = {
      id,
      machineId: widget.machineId,
      machineName: widget.machineName,
      metricKey: widget.metricKey,
      metricName: widget.metricName,
      unit: widget.unit,
      pinnedAt: idx !== -1 ? existing[idx]!.pinnedAt : new Date().toISOString()
    }
    if (idx !== -1) {
      existing[idx] = newWidget
    } else {
      existing.push(newWidget)
    }
    return savePinned(existing)
  }

  const unpinFromOverview = (widgetId: string): boolean => {
    if (typeof window === 'undefined') return false
    return savePinned(getPinnedWidgets().filter(w => w.id !== widgetId))
  }

  return {
    metrics,
    userDefinedMetrics,
    builtinMetrics,
    isLoading,
    fetchMetrics,
    createCustomMetric,
    deleteCustomMetric,
    getMetricByKey,
    catalogItems,
    isCatalogLoading,
    fetchCatalog,
    getPinnedWidgets,
    pinnedWidgetId,
    pinToOverview,
    unpinFromOverview
  }
}
