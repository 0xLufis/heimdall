import { describe, it, expect } from 'vitest'
import { backendErrorMessage, isRequestRefused } from '~/utils/fetchError'

// A refused request (backend 4xx) is shown to the user with the backend's reason and never kept as a
// local / offline copy; only failures a retry can fix are queued.
describe('backend refusals', () => {
  it('reads the backend ApiError message before problem-document fields', () => {
    expect(backendErrorMessage({ code: 1, codeName: 'InvalidInput', message: "assignedTo 'Ghost' is not a known user." } as any, 'x'))
      .toBe("assignedTo 'Ghost' is not a known user.")
    expect(backendErrorMessage({ Message: 'Pascal' }, 'x')).toBe('Pascal')
    expect(backendErrorMessage({ title: 'One or more validation errors occurred.', detail: 'Name is required.' }, 'x')).toBe('Name is required.')
    expect(backendErrorMessage({ title: 'Forbidden' }, 'x')).toBe('Forbidden')
    expect(backendErrorMessage({ message: '   ' }, 'fallback')).toBe('fallback')
    expect(backendErrorMessage(undefined, 'fallback')).toBe('fallback')
  })

  it('treats 4xx as refused except an expired session, a timeout and rate limiting', () => {
    const err = (status?: number) => Object.assign(new Error('x'), status === undefined ? {} : { statusCode: status })
    for (const status of [400, 403, 404, 409, 422]) expect(isRequestRefused(err(status)), String(status)).toBe(true)
    for (const status of [401, 408, 429, 500, 502, 503]) expect(isRequestRefused(err(status)), String(status)).toBe(false)
    expect(isRequestRefused(err())).toBe(false) // no answer at all (offline)
    expect(isRequestRefused({ response: { status: 400 } })).toBe(true)
    expect(isRequestRefused('boom')).toBe(false)
  })
})
