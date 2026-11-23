import type { RecipeSourceType } from '~/types/telemetry'

export type MetricCategory =
  | 'thermal'
  | 'vibration'
  | 'jitter'
  | 'resources'
  | 'pneumatics'
  | 'fieldbus'
  | 'cycle'
  | 'custom'

export interface UserTelemetryMetric {
  id: string
  key: string
  name: string
  description?: string
  unit: string
  category: MetricCategory
  dataType?: 'Boolean' | 'Int' | 'Float' | 'String'
  updateFrequencyMs?: number
  sourceType: RecipeSourceType
  pathOrSymbol?: string
  activeControllers?: string[]
  nominalValue: number
  upperTolerance: number
  lowerTolerance: number
  isUserDefined: boolean
  createdAt: string
  updatedAt?: string
}

export interface TelemetryDataPointCatalogItem {
  id: string
  key: string
  name: string
  description: string
  category: string
  dataType: 'Boolean' | 'Int' | 'Float' | 'String'
  unit: string
  updateFrequencyMs: number
  sourceType: string
  pathOrSymbol: string
  activeControllers: string[]
  nominalValue: number
  upperTolerance: number
  lowerTolerance: number
}

/**
 * A station measurement pinned to the overview (kept per browser). Only what it is: the overview reads the current
 * value from the station's telemetry, never from the pin (a value stored at pin time would be shown as if current).
 */
export interface PinnedTelemetryWidget {
  id: string
  machineId: string
  machineName: string
  /** A live stream metric (`STREAM_METRICS`: cycleTimeMs, vibrationMmS, spindleTempC, spindleRpm, powerKw, frequencyHz). */
  metricKey: string
  metricName: string
  unit: string
  pinnedAt: string
}

export interface CreateTelemetryMetricInput {
  key: string
  name: string
  description?: string
  unit: string
  category: MetricCategory
  dataType?: 'Boolean' | 'Int' | 'Float' | 'String'
  updateFrequencyMs?: number
  sourceType?: RecipeSourceType
  pathOrSymbol?: string
  nominalValue: number
  upperTolerance: number
  lowerTolerance: number
}
