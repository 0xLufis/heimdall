/**
 * Typed view of a caught error. What a `catch` receives is `unknown`; in this app it is almost always
 * an ofetch `FetchError` (a `$fetch` call to the BFF), an h3 error (`createError` in a BFF route) or a
 * plain `Error`. This names the fields those carry, so a catch block reads them with type checking
 * instead of through `any`. Used by the app and, by relative import, by the BFF.
 */
export interface FetchErrorLike {
  message?: string
  name?: string
  code?: string
  statusCode?: number
  status?: number
  statusMessage?: string
  statusText?: string
  response?: { status?: number; _data?: FetchErrorData; headers?: { get?: (name: string) => string | null } }
  /** Set by fetch on a timeout / network failure (`TimeoutError`, `AbortError`). */
  cause?: { name?: string; message?: string }
  /** Response body of a failed request (an h3 error's `data`, a backend problem document). */
  data?: FetchErrorData
}

export interface FetchErrorData {
  message?: string
  /** ASP.NET answers some errors with PascalCase bodies. */
  Message?: string
  statusMessage?: string
  error?: string
  title?: string
  detail?: string
  errors?: unknown
  data?: unknown
  [key: string]: unknown
}

/**
 * The caught value as a {@link FetchErrorLike}: the same object when it is one, otherwise an empty
 * record (a thrown string or number has none of these fields, exactly as `err?.message` on it gave
 * `undefined` before).
 */
export function asFetchError(caught: unknown): FetchErrorLike {
  return typeof caught === 'object' && caught !== null ? (caught as FetchErrorLike) : {}
}

/** HTTP status of a failed request, wherever the error type keeps it. */
export function fetchErrorStatus(caught: unknown): number | undefined {
  const e = asFetchError(caught)
  return e.statusCode ?? e.status ?? e.response?.status
}

/** Seconds a 429 asks the caller to wait (`Retry-After`), when the response says. */
export function retryAfterSeconds(caught: unknown): number | null {
  const raw = asFetchError(caught).response?.headers?.get?.('retry-after')
  const seconds = raw == null || raw === '' ? NaN : Number(raw)
  return Number.isFinite(seconds) && seconds >= 0 ? Math.ceil(seconds) : null
}

/** "Too many requests. Try again in 12 s." for a 429, from `Retry-After` when present. */
export function tooManyRequestsMessage(caught: unknown): string {
  const seconds = retryAfterSeconds(caught)
  return seconds === null ? 'Too many requests. Try again in a moment.' : `Too many requests. Try again in ${seconds} s.`
}

/** HTTP status of a request body over the BFF's limit (`server/utils/requestBodyLimit.ts`). */
const PAYLOAD_TOO_LARGE = 413

/**
 * The most specific message a failed BFF / backend request carries, or `fallback`: a BFF error's `statusMessage`
 * (h3 `createError`, how every BFF route fails, `server/utils/backendError.ts`), an `ApiError.message`, an ASP.NET
 * ProblemDetails `detail` / validation message / `title` ({@link problemDetailsMessage}). A rate-limited
 * request (429) always reads as one, with the wait when the response names it, instead of the
 * caller's "could not be loaded" fallback; a body over the limit (413) reads as the limit it broke
 * (the error's `message`), not as the bare status text "Payload Too Large".
 */
export function fetchErrorMessage(caught: unknown, fallback: string): string {
  const e = asFetchError(caught)
  const status = fetchErrorStatus(caught)
  if (status === 429) return tooManyRequestsMessage(caught)
  if (status === PAYLOAD_TOO_LARGE && e.data?.message) return e.data.message
  return e.data?.statusMessage || e.data?.message || problemDetailsMessage(e.data) || e.statusMessage || e.message || fallback
}

/**
 * The message of an ASP.NET ProblemDetails body (`{ type, title, status, detail, errors }`, what the .NET backend
 * answers when the app calls it directly): the `detail`, else the first validation message of `errors` with the
 * `title`, else the `title`; undefined for any other body.
 */
export function problemDetailsMessage(data: FetchErrorData | null | undefined): string | undefined {
  if (!data || typeof data !== 'object') return undefined
  const text = (value: unknown) => (typeof value === 'string' && value.trim() ? value.trim() : undefined)
  const detail = text(data.detail)
  if (detail) return detail
  const title = text(data.title)
  const errors = data.errors
  if (errors && typeof errors === 'object' && !Array.isArray(errors)) {
    const first = Object.values(errors as Record<string, unknown>).flat().map(text).find(Boolean)
    if (first) return title ? `${title} ${first}` : first
  }
  return title
}

/**
 * The message of a backend error body: `ApiError.message` (camel or PascalCase), a problem document's
 * `detail` / `title`, or `error`; `fallback` when the body has none. The BFF passes it on as the
 * `statusMessage` of the 4xx it relays, so the user reads why the backend refused.
 */
export function backendErrorMessage(data: FetchErrorData | null | undefined, fallback: string): string {
  const text = (value: unknown) => (typeof value === 'string' && value.trim() ? value.trim() : undefined)
  return text(data?.message) || text(data?.Message) || problemDetailsMessage(data) || text(data?.error) || fallback
}

/** Client errors that a retry cannot fix (401 a new sign-in, 408 / 429 a later attempt can). */
const RETRYABLE_CLIENT_STATUSES = new Set([401, 408, 429])

/**
 * True when the server refused the request for what it says (400 validation, 403, 404, 409, ...):
 * sending it again unchanged fails the same way. Offline queues and "save anyway" fallbacks act only
 * on the other failures (no answer, 5xx, an expired session), never keep a refused request as a
 * local copy.
 */
export function isRequestRefused(caught: unknown): boolean {
  const status = fetchErrorStatus(caught)
  return status !== undefined && status >= 400 && status < 500 && !RETRYABLE_CLIENT_STATUSES.has(status)
}
