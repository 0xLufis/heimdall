import { afterEach, describe, expect, it, vi } from 'vitest'
import { API_V1_PREFIX, apiV1, apiV1Path, apiV1Url } from '~/utils/apiV1'
import { API_ERROR_CODES, apiErrorOf, fetchErrorMessage, fetchErrorStatus, guardRefusalMessage, isRequestRefused } from '~/utils/fetchError'

/**
 * The app's entry point for direct calls to the backend's `/api/v1` (app/utils/apiV1.ts) and how their errors read
 * (app/utils/fetchError.ts): the backend answers an `ApiError` `{ code, codeName, message, details }` or a
 * ProblemDetails, and its own guards (module gate, cross-site request guard) get wording a user can act on.
 */
afterEach(() => { delete (globalThis as any).$fetch })

/** What ofetch rejects with for a backend refusal: status and the parsed body as `data`. */
function fetchError(status: number, data: unknown) {
  return Object.assign(new Error(`[POST] "/api/v1/x": ${status}`), { statusCode: status, status, data, response: { status, _data: data, headers: new Headers() } })
}

describe('apiV1 paths', () => {
  it('prefixes backend paths with /api/v1, keeping the query', () => {
    expect(API_V1_PREFIX).toBe('/api/v1')
    expect(apiV1Path('Machine')).toBe('/api/v1/Machine')
    expect(apiV1Path('/tickets/page?status=Open')).toBe('/api/v1/tickets/page?status=Open')
    expect(apiV1Path('')).toBe('/api/v1')
  })

  it('refuses paths that would leave /api/v1 or already name it', () => {
    for (const bad of ['../auth/get-session', 'a/../../x', 'a/./b', 'api/v1/Machine', '/api/proxy/x', 'a\\b']) {
      expect(() => apiV1Path(bad), bad).toThrow(/not a backend API path/)
    }
  })

  it('encodes each interpolated value as one segment', () => {
    expect(apiV1Url`ClientPc/${'pc 1/../x'}/remote-access`).toBe('/api/v1/ClientPc/pc%201%2F..%2Fx/remote-access')
    expect(apiV1Url`Delegation/user/${'u-1'}/dedicate-machine/${42}`).toBe('/api/v1/Delegation/user/u-1/dedicate-machine/42')
  })
})

describe('apiV1 calls', () => {
  it('calls $fetch on the web origin with the options as given', async () => {
    const $fetch = vi.fn(async () => ({ ok: true }))
    ;(globalThis as any).$fetch = $fetch
    await expect(apiV1('Machine/organization-types', { method: 'PUT', body: { a: 1 } })).resolves.toEqual({ ok: true })
    await apiV1(apiV1Url`ClientPc/${'a b'}`)
    expect($fetch.mock.calls).toEqual([
      ['/api/v1/Machine/organization-types', { method: 'PUT', body: { a: 1 } }],
      ['/api/v1/ClientPc/a%20b', undefined]
    ])
  })

  it('rejects with the backend error unchanged (no fallback)', async () => {
    const error = fetchError(403, { code: 3005, codeName: 'AccessDenied', message: 'Access denied for the requested operation.' })
    ;(globalThis as any).$fetch = vi.fn(async () => { throw error })
    await expect(apiV1('systemsettings')).rejects.toBe(error)
  })
})

describe('backend error shapes', () => {
  it('reads the ApiError shape, camel or PascalCase', () => {
    expect(apiErrorOf(fetchError(409, { code: 2002, codeName: 'DuplicateEntity', message: 'Exists.', details: 'name' }))).toEqual({ code: 2002, codeName: 'DuplicateEntity', message: 'Exists.', details: 'name' })
    expect(apiErrorOf(fetchError(404, { Code: 2001, CodeName: 'EntityNotFound', Message: 'Gone.' }))).toEqual({ code: 2001, codeName: 'EntityNotFound', message: 'Gone.' })
    expect(apiErrorOf(fetchError(400, { title: 'Bad', status: 400 }))).toBeUndefined()
    expect(apiErrorOf(new Error('network'))).toBeUndefined()
  })

  it('words a disabled module and names it', () => {
    const err = fetchError(503, { code: API_ERROR_CODES.ModuleDisabled, codeName: 'ModuleDisabled', message: 'Service Unavailable: Module \'ticketing\' is currently disabled on this instance.', details: 'ticketing' })
    expect(guardRefusalMessage(err)).toBe('The ticketing module is disabled on this Heimdall installation, so this is not available.')
    expect(fetchErrorMessage(err, 'Tickets could not be loaded.')).toBe(guardRefusalMessage(err))
    expect(fetchErrorStatus(err)).toBe(503)
    expect(isRequestRefused(err)).toBe(false)
  })

  it('words a cross-site refusal with what to do', () => {
    const err = fetchError(403, { code: API_ERROR_CODES.CrossSiteRequestRejected, codeName: 'CrossSiteRequestRejected', message: 'Cross-site request refused.', details: 'origin http://x' })
    expect(fetchErrorMessage(err, 'Save failed.')).toMatch(/did not come from the Heimdall web app's own address/)
    expect(isRequestRefused(err)).toBe(true)
  })

  it('keeps the ApiError message and ProblemDetails reading for everything else', () => {
    expect(fetchErrorMessage(fetchError(409, { code: 2002, codeName: 'DuplicateEntity', message: 'A rule for this OU exists.' }), 'x')).toBe('A rule for this OU exists.')
    expect(fetchErrorMessage(fetchError(400, { title: 'One or more validation errors occurred.', errors: { Name: ['The Name field is required.'] } }), 'x'))
      .toBe('One or more validation errors occurred. The Name field is required.')
    expect(fetchErrorMessage(fetchError(404, { title: 'Not Found', status: 404, detail: 'Machine m-1 was not found.' }), 'x')).toBe('Machine m-1 was not found.')
  })
})
