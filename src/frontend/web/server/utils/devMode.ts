/**
 * Development switches of the BFF, in one place.
 *
 * Two gates: the build must contain the dev features (`__HEIMDALL_DEV__`: `nuxi dev`, Vitest or
 * `HEIMDALL_DEV_BUILD=true`; a production `nuxi build` does not, and these functions are then constant
 * `false`), and `HEIMDALL_ENABLE_DEV=true` (set by `.env.dev`) must switch them on at run time; a
 * non-production `NODE_ENV` alone never enables anything here. There is no separate demo flag: demo datasets run with the
 * same switch (see seed_data/demo/README.md).
 */

/** Explicit dev mode (`HEIMDALL_ENABLE_DEV=true`) or a Vitest run. */
export function isExplicitDevMode(): boolean {
  if (!__HEIMDALL_DEV__) return false
  return process.env.HEIMDALL_ENABLE_DEV === 'true' || process.env.VITEST === 'true'
}

/**
 * Kiosk terminal routes (`/api/terminal/*`) skip authentication entirely. Only with an explicit
 * `HEIMDALL_ENABLE_DEV=true`, and never when `NODE_ENV=production`, whatever else is set.
 * Vitest does not enable it, so the tests exercise the real authentication paths.
 * `HEIMDALL_TERMINAL_DEV_BYPASS=false` turns it off while the other dev features stay on (the SSO
 * simulation, the demo kiosk tokens): a dev stack that tests the real workstation pairing.
 */
export function isTerminalAuthBypassEnabled(): boolean {
  if (!__HEIMDALL_DEV__) return false
  if (process.env.NODE_ENV === 'production') return false
  if (process.env.HEIMDALL_TERMINAL_DEV_BYPASS === 'false') return false
  return process.env.HEIMDALL_ENABLE_DEV === 'true'
}

/**
 * The development Azure SSO simulation (`/api/auth/sso/simulate`, which signs anyone in as any
 * directory user) is available only with an explicit `HEIMDALL_ENABLE_DEV=true` (or Vitest), and
 * never when `NODE_ENV=production`, whatever else is set. A non-production NODE_ENV alone used to
 * enable it.
 */
export function isSsoSimulationEnabled(): boolean {
  if (!__HEIMDALL_DEV__) return false
  if (process.env.NODE_ENV === 'production') return false
  return isExplicitDevMode()
}
