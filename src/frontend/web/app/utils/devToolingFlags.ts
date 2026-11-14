import { parseEnvBoolean } from './moduleFlags'

/** Environment variable that turns Nuxt DevTools on for `nuxt dev`. */
export const NUXT_DEVTOOLS_ENV = 'HEIMDALL_NUXT_DEVTOOLS'

/**
 * Nuxt DevTools is opt-in: only under `NODE_ENV=development` and only with
 * `HEIMDALL_NUXT_DEVTOOLS=true`. It keeps module graphs, payload inspectors and the Vite plugin
 * inspector in the Vite main process, which keeps growing over a long dev session.
 */
export function isNuxtDevtoolsEnabled(env: Record<string, string | undefined>): boolean {
  return env.NODE_ENV === 'development' && parseEnvBoolean(env[NUXT_DEVTOOLS_ENV]) === true
}

/** Build flag that forces dev features into (`true`) or out of (`false`) a build. */
export const DEV_FEATURES_BUILD_ENV = 'HEIMDALL_DEV_BUILD'

/**
 * Whether this build contains the dev features (`__HEIMDALL_DEV__`): the SSO simulation, `/api/dev/*`,
 * `/api/ad-mock/*`, the simulator proxy and panel, the kiosk dev bypass, the dev bootstrap plugins, and the
 * debug features (diagnostic snapshot panel, raw-stream option, alert-rule sandbox, persona simulation).
 * `nuxi dev` builds have them, `nuxi build` builds do not, unless `HEIMDALL_DEV_BUILD=true|false` says
 * otherwise (a demo build with dev features: `HEIMDALL_DEV_BUILD=true bun x nuxi build`). The runtime
 * switches `HEIMDALL_ENABLE_DEV` and `HEIMDALL_ENABLE_DEBUG` are second gates inside such builds.
 */
export function isDevFeaturesBuild(env: Record<string, string | undefined>, devServer: boolean): boolean {
  return parseEnvBoolean(env[DEV_FEATURES_BUILD_ENV]) ?? devServer
}

/** Runtime switches that only act in a build with the dev / debug features (`__HEIMDALL_DEV__`). */
export const DEV_AND_DEBUG_RUNTIME_SWITCHES = [
  'HEIMDALL_ENABLE_DEV',
  'HEIMDALL_ENABLE_DEBUG',
  'HEIMDALL_DEBUG',
  'HEIMDALL_ENABLE_SIMULATION',
  'NUXT_PUBLIC_ENABLE_DEV_FEATURES',
  'NUXT_PUBLIC_ENABLE_DEBUG_FEATURES',
  'NUXT_PUBLIC_ENABLE_SIMULATION'
] as const

/**
 * The dev / debug runtime switches that are set to true although the build has no dev or debug features
 * (`devBuild` false): a release build ignores them, and the BFF says so at start-up
 * (server/plugins/buildFeatureNotice.ts), like the backend's and agent's `DevFeaturesNotInBuild` /
 * `DebugFeaturesNotInBuild` warnings.
 */
export function switchesIgnoredByBuild(env: Record<string, string | undefined>, devBuild: boolean): string[] {
  if (devBuild) return []
  return DEV_AND_DEBUG_RUNTIME_SWITCHES.filter(name => parseEnvBoolean(env[name]) === true)
}
