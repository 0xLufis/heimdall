import type { H3Event } from 'h3'

/**
 * The request path the router matches, without the query string: h3's `event.path`, which has percent-encoding
 * decoded except for `%2F` and `%25` and has dot segments NOT resolved. Server middleware decides on this path, never
 * on `getRequestURL(event).pathname`: that one is built with `new URL()`, which resolves `..`, `%2e%2e` and `\`, so
 * `GET /api/organizations/%2e%2e/invitations` was routed to `organizations/[id]/invitations` while the session
 * guard saw the public `/api/invitations` (security review r8 L1).
 */
export function routedPath(event: H3Event): string {
  const path = event.path || event.node?.req?.url || '/'
  const query = path.indexOf('?')
  return query < 0 ? path : path.slice(0, query)
}

/**
 * OCSP over GET carries a base64 request in the path (RFC 6960 A.1), whose `/` clients send as `%2F`; the route
 * checks that segment itself (server/utils/pkiPublicProxy.ts).
 */
const ENCODED_SEPARATOR_ALLOWED = '/api/v1/certificatemanagement/ocsp/'

/**
 * Why `path` (a {@link routedPath}) must not be routed, or null when it may. Refused: a `.` or `..` segment (h3 has
 * already decoded `%2e%2e` to `..`; each segment is decoded once more for paths that did not pass through h3), a
 * backslash (`new URL()` reads it as `/`), an encoded `/` or `\` (`%2F`, `%5C`; except in the OCSP GET path) and
 * broken percent-encoding. Any of these makes the path the router matches differ from what a URL parser, a reverse
 * proxy or the backend would make of it.
 */
export function unsafeRoutedPathReason(path: string): string | null {
  if (path.includes('\\')) return 'a backslash in the path'
  if (/%2f|%5c/i.test(path) && !path.toLowerCase().startsWith(ENCODED_SEPARATOR_ALLOWED)) return 'an encoded path separator'
  for (const raw of path.split('/')) {
    let segment: string
    try {
      segment = decodeURIComponent(raw)
    } catch {
      return 'malformed percent-encoding'
    }
    if (segment === '.' || segment === '..') return 'a dot segment'
  }
  return null
}

/**
 * `value` without trailing `/`. A loop, not `replace(/\/+$/, '')`: V8 retries that expression from every slash of a
 * run that does not end the string, quadratic in the run, and a request path of 16,000 slashes held the event loop for
 * about a second before sign-in (security review r10 D-1).
 */
export function withoutTrailingSlashes(value: string): string {
  let end = value.length
  while (end > 0 && value.charCodeAt(end - 1) === 47) end--
  return value.slice(0, end)
}
