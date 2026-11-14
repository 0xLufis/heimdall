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
 * `/api/ad-mock/*`, the simulator proxy and panel, the kiosk dev bypass, the dev bootstrap plugins.
 * `nuxi dev` builds have them, `nuxi build` builds do not, unless `HEIMDALL_DEV_BUILD=true|false` says
 * otherwise (a demo build with dev features: `HEIMDALL_DEV_BUILD=true bun x nuxi build`). The runtime
 * switch `HEIMDALL_ENABLE_DEV` is a second gate inside such builds.
 */
export function isDevFeaturesBuild(env: Record<string, string | undefined>, devServer: boolean): boolean {
  return parseEnvBoolean(env[DEV_FEATURES_BUILD_ENV]) ?? devServer
}
