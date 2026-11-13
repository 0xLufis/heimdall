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
