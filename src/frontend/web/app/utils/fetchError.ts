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
  response?: { status?: number; _data?: FetchErrorData }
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

/** The most specific message a failed BFF / backend request carries, or `fallback`. */
export function fetchErrorMessage(caught: unknown, fallback: string): string {
  const e = asFetchError(caught)
  return e.data?.statusMessage || e.data?.message || e.statusMessage || e.message || fallback
}
