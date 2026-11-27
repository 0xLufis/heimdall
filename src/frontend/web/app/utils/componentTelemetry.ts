/**
 * Per-component telemetry (backend `/api/v1/machine/{id}/component-telemetry`): station metrics bound
 * to components of the station, each served with its latest value. A component reaches a 3D node
 * through its CAD handle, functional slot or device tag.
 */

export interface ComponentTelemetryBinding {
  componentId: string
  /** Station metric key (`temperature_c`, `dp.main.axis1.ftemp`), 1-64 of letters, digits, `.`, `_`, `-`, `~`. */
  metric: string
  label?: string | null
  unit?: string | null
}

export interface ComponentLiveValue {
  metric: string
  label?: string | null
  unit?: string | null
  value?: number | null
  timestamp?: string | null
  /** `live` (in-process buffer), `history` (latest persisted minute) or null (no value yet). */
  source?: 'live' | 'history' | null
}

export interface ComponentTelemetry {
  componentId: string
  componentName: string
  functionalSlotIdentifier: string
  cadHandle?: string | null
  deviceTag?: string | null
  values: ComponentLiveValue[]
}

export interface StationComponentTelemetry {
  stationId: string
  components: ComponentTelemetry[]
}

/** Most bindings one station may hold (backend `ComponentTelemetryController.MaxBindingsPerStation`). */
export const MAX_COMPONENT_TELEMETRY_BINDINGS = 500
const METRIC_KEY = /^[A-Za-z0-9._~-]{1,64}$/

/** The component whose CAD handle, functional slot or device tag is the 3D node's name (case-insensitive). */
export function componentTelemetryForNode(telemetry: StationComponentTelemetry | null | undefined, nodeName: string): ComponentTelemetry | null {
  if (!telemetry || !nodeName) return null
  const target = nodeName.trim().toUpperCase()
  return telemetry.components.find(c =>
    [c.cadHandle, c.functionalSlotIdentifier, c.deviceTag].some(k => typeof k === 'string' && k.trim().toUpperCase() === target)
  ) ?? null
}

/** `42.1 °C`, `—` without a value. */
export function formatComponentValue(v: Pick<ComponentLiveValue, 'value' | 'unit'>): string {
  if (typeof v.value !== 'number' || !Number.isFinite(v.value)) return '—'
  const rounded = Math.abs(v.value) >= 100 ? v.value.toFixed(0) : Math.abs(v.value) >= 10 ? v.value.toFixed(1) : v.value.toFixed(2)
  return v.unit ? `${rounded} ${v.unit}` : rounded
}

/**
 * Cleans editor rows into the backend body: trims, drops empty rows and exact duplicates; returns
 * the first problem instead when a row is invalid.
 */
/**
 * A refused row: `code` and `params` name the message (`machines.bindings.invalid.<code>`) the editor shows in the
 * current language; `error` is the same sentence in English.
 */
export type ComponentTelemetryBindingProblem =
  | { ok: false; code: 'noComponent' | 'badMetric'; params: { metric: string }; error: string }
  | { ok: false; code: 'tooMany'; params: { max: number }; error: string }

export function normalizeComponentTelemetryBindings(rows: ComponentTelemetryBinding[]): { ok: true; bindings: ComponentTelemetryBinding[] } | ComponentTelemetryBindingProblem {
  const seen = new Set<string>()
  const bindings: ComponentTelemetryBinding[] = []
  for (const row of rows) {
    const componentId = (row.componentId ?? '').trim()
    const metric = (row.metric ?? '').trim()
    if (!componentId && !metric) continue
    if (!componentId) return { ok: false, code: 'noComponent', params: { metric }, error: `Pick a component for metric '${metric}'.` }
    if (!METRIC_KEY.test(metric)) return { ok: false, code: 'badMetric', params: { metric }, error: `Metric '${metric}' must be 1-64 characters of letters, digits, '.', '_', '-', '~'.` }
    const key = `${componentId.toLowerCase()}|${metric}`
    if (seen.has(key)) continue
    seen.add(key)
    const label = row.label?.trim()
    const unit = row.unit?.trim()
    bindings.push({ componentId, metric, ...(label ? { label } : {}), ...(unit ? { unit } : {}) })
  }
  if (bindings.length > MAX_COMPONENT_TELEMETRY_BINDINGS) return { ok: false, code: 'tooMany', params: { max: MAX_COMPONENT_TELEMETRY_BINDINGS }, error: `At most ${MAX_COMPONENT_TELEMETRY_BINDINGS} bindings per station.` }
  return { ok: true, bindings }
}
