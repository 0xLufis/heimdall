/**
 * Build-time constant: true when the build contains the dev and debug features (`nuxi dev`, Vitest, or
 * `HEIMDALL_DEV_BUILD=true`), false in a production `nuxi build`. Replaced by its literal at build time
 * (Vite `define`, Nitro `replace`; see the `heimdall-dev-features` module in nuxt.config.ts), so code
 * behind `if (__HEIMDALL_DEV__)` is removed from production bundles.
 */
declare const __HEIMDALL_DEV__: boolean
