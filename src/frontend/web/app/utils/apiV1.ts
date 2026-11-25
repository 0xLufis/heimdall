/**
 * The app's one entry point for calls to the .NET backend's API, `/api/v1/*` on the web app's own origin. The
 * request goes to the backend unchanged, through the reverse proxy or the web server's pass-through
 * (server/api/v1/[...path].ts): the browser's session cookie authenticates it, and the backend applies the
 * cross-site request guard, module gating, authorization and the tenant scope itself.
 *
 * Errors are not caught here: a refusal rejects with the fetch error, whose `data` is the backend's body (an
 * `ApiError` `{ code, codeName, message, details }` or an ASP.NET ProblemDetails). Read it with
 * `app/utils/fetchError.ts` (`fetchErrorMessage`, `fetchErrorStatus`, `apiErrorOf`, `isRequestRefused`), which knows
 * both shapes and words the backend's own guards (`ModuleDisabled`, `CrossSiteRequestRejected`) for the user.
 * There is no fallback onto a cached or local copy: a refused call stays refused.
 *
 * BFF routes (`/api/<name>` without `v1`: sign-in, organisations and members, MFA, preferences, kiosk, remote
 * desktop) are not called through here; docs/architecture/FRONTEND_AND_PWA.md lists what Nitro still serves.
 */

/** Where the backend's API is mounted on the web origin. */
export const API_V1_PREFIX = '/api/v1'

/**
 * `/api/v1/<path>` for a backend path such as `Machine` or `tickets/page` (a leading `/` is ignored; the query
 * string, if any, goes along). Throws for a path that would leave `/api/v1` (`.` / `..` segments, backslashes) or
 * that already names the prefix: those are programming errors, not user input.
 */
export function apiV1Path(path: string): string {
  const relative = path.replace(/^\/+/, '')
  const pathPart = relative.split(/[?#]/, 1)[0] ?? ''
  const segments = pathPart.split('/')
  if (/^api(\/|$)/i.test(relative) || relative.includes('\\') || segments.some(s => s === '.' || s === '..')) {
    throw new Error(`apiV1Path: "${path}" is not a backend API path below ${API_V1_PREFIX}.`)
  }
  return relative ? `${API_V1_PREFIX}/${relative}` : API_V1_PREFIX
}

/**
 * Tagged template for a backend path with variable parts, each URL-encoded as one path segment:
 * apiV1Url`ClientPc/${id}/remote-access` -> `/api/v1/ClientPc/<id, encoded>/remote-access`.
 */
export function apiV1Url(strings: TemplateStringsArray, ...values: Array<string | number>): string {
  let path = strings[0] ?? ''
  values.forEach((value, i) => {
    path += encodeURIComponent(String(value)) + (strings[i + 1] ?? '')
  })
  return apiV1Path(path)
}

/** Options of {@link apiV1}: those of `$fetch` (method, body as an object for JSON, query, headers, responseType). */
export type ApiV1Options = NonNullable<Parameters<typeof $fetch>[1]>

/**
 * `$fetch` against the backend's API: `path` is a backend path (`Machine`, `tickets/page`, or a full `/api/v1/...`
 * from {@link apiV1Url}). JSON bodies and answers as `$fetch` handles them; rejects with the backend's error as
 * described above.
 */
export function apiV1<T = unknown>(path: string, options?: ApiV1Options): Promise<T> {
  const url = path === API_V1_PREFIX || path.startsWith(`${API_V1_PREFIX}/`) || path.startsWith(`${API_V1_PREFIX}?`) ? path : apiV1Path(path)
  // No options argument when none were given, so a call reads exactly like `$fetch(url)`.
  return (options === undefined ? $fetch<T>(url) : $fetch<T>(url, options as Parameters<typeof $fetch>[1])) as Promise<T>
}
