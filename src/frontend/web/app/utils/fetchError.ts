/**
 * Typed view of a caught error. What a `catch` receives is `unknown`; in this app it is almost always
 * an ofetch `FetchError` (a `$fetch` call to the BFF or the backend's `/api/v1`), an h3 error (`createError` in a BFF route) or a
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
  /** `ApiError` fields ({@link ApiErrorBody}). */
  code?: unknown
  Code?: unknown
  codeName?: unknown
  CodeName?: unknown
  details?: unknown
  Details?: unknown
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

/**
 * The backend's structured error body (`Heimdall.Contracts.Errors.ApiError`): what its own guards and most controllers
 * answer. ASP.NET validation and framework errors answer a ProblemDetails instead ({@link problemDetailsMessage}).
 */
export interface ApiErrorBody {
  /** Numeric `ErrorCode` (e.g. 5004). */
  code: number
  /** The `ErrorCode` name (e.g. `ModuleDisabled`). */
  codeName: string
  message: string
  details?: string
}

/** `ErrorCode` values the app reacts to (src/shared/Heimdall.Contracts/Errors/ErrorCode.cs). */
export const API_ERROR_CODES = {
  /** 403: the backend's cross-site request guard refused a cookie-authenticated request from another origin. */
  CrossSiteRequestRejected: 3017,
  /** 503: the endpoint's platform module is disabled on this installation. */
  ModuleDisabled: 5004
} as const

/**
 * The backend's {@link ApiErrorBody} of a failed request (camel or PascalCase), or undefined when the body is
 * something else (a ProblemDetails, a BFF error, no body).
 */
export function apiErrorOf(caught: unknown): ApiErrorBody | undefined {
  const data = asFetchError(caught).data
  if (!data || typeof data !== 'object') return undefined
  const code = data.code ?? data.Code
  const codeName = data.codeName ?? data.CodeName
  if (typeof code !== 'number' || typeof codeName !== 'string') return undefined
  const message = data.message ?? data.Message
  const details = data.details ?? data.Details
  return { code, codeName, message: typeof message === 'string' ? message : '', ...(typeof details === 'string' ? { details } : {}) }
}

/**
 * The user-facing wording of the backend's own guards, which a caller's "could not be saved" fallback would hide:
 * a disabled module names the module, a cross-site refusal says what to do. Undefined for any other error.
 */
export function guardRefusalMessage(caught: unknown): string | undefined {
  const apiError = apiErrorOf(caught)
  if (!apiError) return undefined
  if (apiError.code === API_ERROR_CODES.ModuleDisabled) {
    const module = apiError.details?.trim()
    return module
      ? `The ${module} module is disabled on this Heimdall installation, so this is not available.`
      : 'The module this belongs to is disabled on this Heimdall installation, so this is not available.'
  }
  if (apiError.code === API_ERROR_CODES.CrossSiteRequestRejected) {
    return 'The server refused the request because it did not come from the Heimdall web app\'s own address. Reload Heimdall from its usual address and try again; if this keeps happening, the reverse proxy\'s forwarding headers need checking (see the production guide).'
  }
  return undefined
}

/** HTTP status of a request body over the BFF's limit (`server/utils/requestBodyLimit.ts`). */
const PAYLOAD_TOO_LARGE = 413

/**
 * The most specific message a failed BFF / backend request carries, or `fallback`: the backend guards' wording
 * ({@link guardRefusalMessage}: a disabled module, a cross-site refusal), a BFF error's `statusMessage`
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
  const guard = guardRefusalMessage(caught)
  if (guard) return guard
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

/** True when the server refused the caller's identity or role (401 / 403): a page shows "no access", not "error". */
export function isAccessRefused(caught: unknown): boolean {
  const status = fetchErrorStatus(caught)
  return status === 401 || status === 403
}

/** A failed page load as `PageState` shows it (`kind`, `message`). */
export interface PageLoadFailure {
  kind: 'forbidden' | 'error'
  message: string
}

/**
 * The page-level state of a failed load: a refusal (401 / 403) is `forbidden` with the page's own
 * sentence naming who may use it (`forbidden`, e.g. an `RBAC_TOOLTIPS` entry), never the bare
 * "Forbidden" status text; any other failure is `error` with the server's message or `fallback`.
 * Render it with `components/common/PageState.vue` in place of the page body, so nothing editable
 * is shown for data that was never loaded.
 */
export function pageLoadFailure(caught: unknown, texts: { forbidden: string; fallback: string }): PageLoadFailure {
  return isAccessRefused(caught)
    ? { kind: 'forbidden', message: texts.forbidden }
    : { kind: 'error', message: fetchErrorMessage(caught, texts.fallback) }
}
