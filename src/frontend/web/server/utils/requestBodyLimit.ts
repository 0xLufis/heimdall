import type { H3Event } from 'h3'
import { createError, getProxyRequestHeaders, getRequestHeader, readRawBody, sendProxy } from 'h3'
import { Readable } from 'node:stream'

/**
 * Request body limits of the BFF's pass-through proxies (backendProxy.ts, the `/hubs/*` route). h3's
 * `proxyRequest` reads the whole body into memory before it contacts the backend, without a limit, so a
 * client could make the BFF buffer gigabytes (the webhook relay and `/hubs/*` need no session at all).
 * These proxies stream the body instead and cut it at a limit, answering 413.
 */
export const BODY_LIMITS = {
  /** The backend's default request limit (Kestrel `MaxRequestBodySize`, 30,000,000 bytes); larger uploads pass their own. */
  backend: 30_000_000,
  /** Task tracker webhooks: the backend's `TaskTrackerWebhookController.MaxBodyBytes`. */
  webhook: 1024 * 1024,
  /** SignalR HTTP legs (negotiate, long-polling sends): hub messages are small (the hub accepts 32 KB). */
  hub: 1024 * 1024,
  /** A kiosk ticket (`POST /api/terminal/ticket`): a few short texts; the backend clips them to 4000 characters. */
  terminalTicket: 16 * 1024,
  /** Every other BFF route that reads its body itself (JSON forms, Better-Auth, Identity Studio): r10 D-3. */
  route: 1024 * 1024,
  /** Documents parsed in the BFF: the machine import (2,000,000 characters of JSON) and the ticket template import. */
  document: 8 * 1024 * 1024,
  /** A ticket attachment upload: the 10 MB file plus the multipart framing. */
  attachment: 10 * 1024 * 1024 + 64 * 1024,
  /** An OCSP request (backend `CertificateRevocationService.MaxOcspRequestBytes`). */
  ocsp: 64 * 1024
} as const

const PAYLOAD_METHODS = new Set(['PATCH', 'POST', 'PUT', 'DELETE'])
const RAW_BODY = Symbol.for('h3RawBody')

/**
 * The 413 for a body over the limit. The rest of that body is never read, so the connection cannot carry
 * another request (a keep-alive client would wait on it): the response closes it.
 */
function tooLarge(event: H3Event, maxBytes: number) {
  try {
    event.node?.res?.setHeader('connection', 'close')
  } catch {
    // Headers already sent: the connection ends with the failed response anyway.
  }
  return createError({ statusCode: 413, statusMessage: 'Payload Too Large', message: `The request body is larger than ${maxBytes} bytes.` })
}

export interface LimitedBody {
  body?: BodyInit
  duplex?: 'half'
  /** True once a streamed body went past the limit (the proxied request then fails). */
  exceeded: () => boolean
}

/**
 * The request body for a proxied call, at most `maxBytes`: a declared Content-Length above the limit is
 * refused (413) before anything is read; a request socket's body is streamed with backpressure and the
 * stream fails at the limit (chunked uploads). A body that is already in memory (read earlier by the
 * route, an internal call) is checked by size.
 */
export async function limitedRequestBody(event: H3Event, maxBytes: number): Promise<LimitedBody> {
  let exceeded = false
  const result: LimitedBody = { exceeded: () => exceeded }
  if (!PAYLOAD_METHODS.has(event.method)) return result
  const declared = Number(getRequestHeader(event, 'content-length'))
  if (Number.isFinite(declared) && declared > maxBytes) throw tooLarge(event, maxBytes)

  const req = event.node?.req
  // Streamed only from a request socket that has not been read yet; an internal call (unenv), a web
  // request, a body some code already read, or anything that is no readable stream goes through readRawBody.
  const inMemory = !req || typeof (req as { pipe?: unknown }).pipe !== 'function' ||
    (event as { web?: { request?: { body?: unknown } } }).web?.request?.body || (event as { _requestBody?: unknown })._requestBody ||
    RAW_BODY in req || 'rawBody' in req || 'body' in req || '__unenv__' in req
  if (inMemory) {
    const raw = await readRawBody(event, false)
    if (raw && raw.byteLength > maxBytes) throw tooLarge(event, maxBytes)
    // A Buffer is a valid fetch body (TypeScript's DOM types want an ArrayBuffer-backed view).
    if (raw) result.body = raw as unknown as BodyInit
    return result
  }

  let total = 0
  result.body = (Readable.toWeb(req) as ReadableStream<Uint8Array>).pipeThrough(new TransformStream<Uint8Array, Uint8Array>({
    transform(chunk, controller) {
      total += chunk.byteLength
      if (total > maxBytes) {
        exceeded = true
        controller.error(tooLarge(event, maxBytes))
        return
      }
      controller.enqueue(chunk)
    }
  }))
  result.duplex = 'half'
  return result
}

/**
 * `fetch` that gives up (a `TimeoutError`) when the response headers have not arrived within `timeoutMs`; a
 * response that has started is streamed for as long as it takes (large model / file downloads).
 */
function fetchWithHeadersTimeout(timeoutMs: number): typeof fetch {
  return async (input, init) => {
    const controller = new AbortController()
    const timer = setTimeout(() => controller.abort(new DOMException(`No response within ${timeoutMs} ms`, 'TimeoutError')), timeoutMs)
    try {
      return await fetch(input, { ...init, signal: controller.signal })
    } finally {
      clearTimeout(timer)
    }
  }
}

/**
 * h3's `proxyRequest` with a streamed, size-limited body ({@link limitedRequestBody}): the client's headers
 * (as `proxyRequest` forwards them) overlaid with `headers`, redirects not followed. Throws 413 when the
 * body is too large, else whatever `sendProxy` throws (502 when the backend cannot be reached, its `cause` a
 * `TimeoutError` when `headersTimeoutMs` ran out before the backend answered).
 */
export async function proxyWithBodyLimit(event: H3Event, target: string, options: { headers?: Record<string, string>; maxBodyBytes: number; headersTimeoutMs?: number }) {
  const limited = await limitedRequestBody(event, options.maxBodyBytes)
  const headers = new Headers(getProxyRequestHeaders(event) as Record<string, string>)
  for (const [key, value] of Object.entries(options.headers ?? {})) headers.set(key, value)
  try {
    return await sendProxy(event, target, {
      ...(options.headersTimeoutMs ? { fetch: fetchWithHeadersTimeout(options.headersTimeoutMs) } : {}),
      fetchOptions: {
        method: event.method,
        headers,
        redirect: 'manual',
        ...(limited.body !== undefined ? { body: limited.body } : {}),
        ...(limited.duplex ? { duplex: limited.duplex } : {})
      } as RequestInit
    })
  } catch (err) {
    if (limited.exceeded()) throw tooLarge(event, options.maxBodyBytes)
    throw err
  }
}

/**
 * The whole request body as a Buffer, at most `maxBytes`, for a route that parses the body itself instead
 * of proxying it: a declared Content-Length above the limit is refused (413) before anything is read, and
 * a streamed body is cut at the limit (413). Undefined without a body.
 */
export async function readLimitedBody(event: H3Event, maxBytes: number): Promise<Buffer | undefined> {
  const limited = await limitedRequestBody(event, maxBytes)
  const body = limited.body as unknown
  if (body === undefined || body === null) return undefined
  if (Buffer.isBuffer(body)) return body
  if (typeof body === 'string') return Buffer.from(body)
  try {
    return Buffer.from(await new Response(body as ReadableStream<Uint8Array>).arrayBuffer())
  } catch (err) {
    if (limited.exceeded()) throw tooLarge(event, maxBytes)
    throw err
  }
}

/**
 * Caps a route's body at `maxBytes` on the stream, for routes that read it with h3's `readBody`, `readRawBody`,
 * `readMultipartFormData` or `toWebRequest` (Better-Auth, Identity Studio), which buffer without a limit (security
 * review r10 D-3). A declared Content-Length above the limit is refused (413) at once. Otherwise the body is left
 * unread until the route asks for it (so a route that refuses the caller first never reads it), then collected up
 * to the limit and handed to h3 as the request's raw body: a chunked body past the limit fails the read with 413
 * and the rest of it is never read (the response closes the connection). h3 reuses the collected body for every
 * later read in the same request.
 */
export function limitRouteBody(event: H3Event, maxBytes: number): void {
  if (!PAYLOAD_METHODS.has(event.method)) return
  const declared = Number(getRequestHeader(event, 'content-length'))
  if (Number.isFinite(declared) && declared > maxBytes) throw tooLarge(event, maxBytes)
  const req = event.node?.req as (NonNullable<H3Event['node']>['req'] & Record<PropertyKey, unknown>) | undefined
  // A body already in memory (an internal call, a web request, a body read earlier) needs no stream limit.
  if (!req || typeof req.on !== 'function' || (event as { web?: { request?: { body?: unknown } } }).web?.request?.body ||
    (event as { _requestBody?: unknown })._requestBody || RAW_BODY in req || 'rawBody' in req || 'body' in req || '__unenv__' in req) return

  let collected: Promise<Buffer> | undefined
  const collect = () => new Promise<Buffer>((resolve, reject) => {
    const chunks: Buffer[] = []
    let total = 0
    let ended = false
    const onData = (chunk: Buffer) => {
      total += chunk.byteLength
      if (total > maxBytes) {
        req.off('data', onData)
        req.pause()
        reject(tooLarge(event, maxBytes))
        return
      }
      chunks.push(chunk)
    }
    req.on('data', onData)
    req.once('end', () => {
      ended = true
      resolve(Buffer.concat(chunks))
    })
    req.once('error', reject)
    req.once('close', () => {
      if (!ended) reject(createError({ statusCode: 400, statusMessage: 'The request body was not completed.' }))
    })
  })
  // A thenable, not a promise: nothing is read before a route awaits the body.
  req[RAW_BODY] = {
    then(onFulfilled?: (value: Buffer) => unknown, onRejected?: (reason: unknown) => unknown) {
      collected ??= collect()
      return collected.then(onFulfilled, onRejected)
    }
  }
}
