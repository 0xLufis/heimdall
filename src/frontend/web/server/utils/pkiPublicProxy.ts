import { forwardedForHeaders } from './forwardedFor'
import type { H3Event } from 'h3'
import { createError, getMethod, getRequestURL, proxyRequest } from 'h3'
import { sanitizeProxyPath } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'

/**
 * Anonymous revocation endpoints of the Heimdall CA, served on the web app's origin so certificates
 * issued with `HEIMDALL_PKI_PUBLIC_URL` pointing at it resolve their CRL distribution point and OCSP
 * address (`<url>/api/v1/certificatemanagement/crl?ca=` and `.../ocsp`). Public data signed by the
 * CA: the request is forwarded without any caller credentials (no cookie, bearer or tenant header),
 * and only these three paths are reachable (listed in `PUBLIC_API_ROUTES`).
 */

/** Largest OCSP request forwarded (backend `CertificateRevocationService.MaxOcspRequestBytes` is the authority). */
export const MAX_OCSP_REQUEST_BYTES = 64 * 1024

/**
 * The OCSP GET request path segment: base64 DER (URL-encoded or not, may contain `/`), re-encoded as
 * one segment; null when it is not base64 or too long.
 */
export function ocspGetSegment(raw: string): string | null {
  let decoded: string
  try {
    decoded = decodeURIComponent(raw)
  } catch {
    return null
  }
  if (!decoded || decoded.length > Math.ceil(MAX_OCSP_REQUEST_BYTES / 3) * 4 || !/^[A-Za-z0-9+/=]+$/.test(decoded)) return null
  return encodeURIComponent(decoded)
}

/** `proxy` is h3's `proxyRequest` (a parameter for tests). */
export async function forwardPkiPublic(event: H3Event, subPath: 'crl' | 'ocsp' | `ocsp/${string}`, proxy: typeof proxyRequest = proxyRequest) {
  let safe: string | null
  if (subPath.startsWith('ocsp/')) {
    const segment = ocspGetSegment(subPath.slice(5))
    safe = segment === null ? null : `ocsp/${segment}`
  } else {
    safe = sanitizeProxyPath(subPath)
  }
  if (safe === null) throw createError({ statusCode: 400, statusMessage: 'Invalid path.' })
  const search = getRequestURL(event).search
  const target = `${backendBaseUrl()}/api/v1/certificatemanagement/${safe}${search}`
  const length = Number(event.node.req.headers['content-length'] || 0)
  if (getMethod(event) === 'POST' && length > MAX_OCSP_REQUEST_BYTES) {
    throw createError({ statusCode: 413, statusMessage: 'OCSP request too large.' })
  }
  // Only what the responder needs; never the browser's cookies or a client tenant header.
  const headers: Record<string, string> = {}
  const contentType = event.node.req.headers['content-type']
  if (typeof contentType === 'string') headers['content-type'] = contentType
  // The relying party's address, for the backend's per-caller limit on OCSP / CRL (read before the
  // request headers are cleared below).
  Object.assign(headers, forwardedForHeaders(event))
  for (const name of Object.keys(event.node.req.headers)) {
    if (!['host', 'content-type', 'content-length'].includes(name.toLowerCase())) delete event.node.req.headers[name]
  }
  try {
    return await proxy(event, target, { headers, fetchOptions: { redirect: 'manual' as const } })
  } catch (err) {
    console.warn(`[PkiPublic] backend unreachable for ${safe}:`, (err as Error)?.message || err)
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is currently unavailable.' })
  }
}
