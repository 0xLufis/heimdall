import { createError } from 'h3'
import { resolveModuleFlagsFromEnv, parseEnvBoolean } from '../../app/utils/moduleFlags'

export { resolveModuleFlagsFromEnv, parseEnvBoolean }

export interface ServerFeatureFlags {
  enableDevFeatures: boolean
  enableDebugFeatures: boolean
  enableSimulation: boolean
  enableTicketing: boolean
  enableInventory: boolean
  enableTelemetry: boolean
}

/**
 * Evaluates feature flags for the Nitro server / BFF layer. Dev features, debug features and the simulation exist
 * only in builds with `__HEIMDALL_DEV__` (see server/utils/devMode.ts); elsewhere all three are always false.
 * - enableDevFeatures: Enabled if HEIMDALL_ENABLE_DEV === 'true' or NODE_ENV !== 'production'. In production, default is false.
 * - enableDebugFeatures: Dev builds only; there enabled if HEIMDALL_ENABLE_DEBUG === 'true' or HEIMDALL_DEBUG === 'true'.
 * - enableSimulation: Enabled if HEIMDALL_ENABLE_SIMULATION === 'true' or (!isProduction && enableDevFeatures && HEIMDALL_ENABLE_SIMULATION !== 'false').
 * - enableTicketing, enableInventory, enableTelemetry: Resolved from env variables, presets, inclusion/exclusion lists, or defaults.
 */
export function getFeatureFlags(): ServerFeatureFlags {
  const isProduction = process.env.NODE_ENV === 'production'
  // A build without the dev features (`__HEIMDALL_DEV__` false: production `nuxi build`) has none to enable.
  const enableDevFeatures = __HEIMDALL_DEV__ && (
    parseEnvBoolean(process.env.HEIMDALL_ENABLE_DEV) ??
    (!isProduction && process.env.HEIMDALL_ENABLE_DEV !== 'false'))
  // Debug features share the dev features' build flag: none in a production build.
  const enableDebugFeatures = __HEIMDALL_DEV__ && (
    parseEnvBoolean(process.env.HEIMDALL_ENABLE_DEBUG) ??
    parseEnvBoolean(process.env.HEIMDALL_DEBUG) ??
    false)
  const enableSimulation = __HEIMDALL_DEV__ && (
    parseEnvBoolean(process.env.HEIMDALL_ENABLE_SIMULATION) ??
    (enableDevFeatures && process.env.HEIMDALL_ENABLE_SIMULATION !== 'false'))

  const moduleFlags = resolveModuleFlagsFromEnv(process.env)

  return {
    enableDevFeatures,
    enableDebugFeatures,
    enableSimulation,
    enableTicketing: moduleFlags.enableTicketing,
    enableInventory: moduleFlags.enableInventory,
    enableTelemetry: moduleFlags.enableTelemetry
  }
}

export const featureFlags = {
  get enableDevFeatures(): boolean {
    return getFeatureFlags().enableDevFeatures
  },
  get enableDebugFeatures(): boolean {
    return getFeatureFlags().enableDebugFeatures
  },
  get enableSimulation(): boolean {
    return getFeatureFlags().enableSimulation
  },
  get enableTicketing(): boolean {
    return getFeatureFlags().enableTicketing
  },
  get enableInventory(): boolean {
    return getFeatureFlags().enableInventory
  },
  get enableTelemetry(): boolean {
    return getFeatureFlags().enableTelemetry
  }
}

/**
 * Throws a 403 Forbidden error if development features are disabled.
 */
export function assertDevFeaturesEnabled(): void {
  if (!getFeatureFlags().enableDevFeatures) {
    throw createError({
      statusCode: 403,
      statusMessage: 'Forbidden: Development features are disabled in this environment.'
    })
  }
}

/**
 * Throws a 403 Forbidden error if debug features are disabled.
 */
export function assertDebugFeaturesEnabled(): void {
  if (!getFeatureFlags().enableDebugFeatures) {
    throw createError({
      statusCode: 403,
      statusMessage: 'Forbidden: Debug features are disabled in this environment.'
    })
  }
}

/**
 * Throws a 403 Forbidden error if simulation features are disabled.
 */
export function assertSimulationEnabled(): void {
  if (!getFeatureFlags().enableSimulation || !getFeatureFlags().enableDevFeatures) {
    throw createError({
      statusCode: 403,
      statusMessage: 'Forbidden: Simulation features are disabled in this environment.'
    })
  }
}

/**
 * Throws a 503 Service Unavailable error if the specified platform module is disabled.
 */
export function assertModuleEnabled(module: 'core' | 'ticketing' | 'inventory' | 'telemetry'): void {
  if (module === 'core') return
  const flags = getFeatureFlags()
  if (module === 'ticketing' && !flags.enableTicketing) {
    throw createError({
      statusCode: 503,
      statusMessage: 'Service Unavailable: Module \'ticketing\' is currently disabled on this instance.'
    })
  }
  if (module === 'inventory' && !flags.enableInventory) {
    throw createError({
      statusCode: 503,
      statusMessage: 'Service Unavailable: Module \'inventory\' is currently disabled on this instance.'
    })
  }
  if (module === 'telemetry' && !flags.enableTelemetry) {
    throw createError({
      statusCode: 503,
      statusMessage: 'Service Unavailable: Module \'telemetry\' is currently disabled on this instance.'
    })
  }
}
