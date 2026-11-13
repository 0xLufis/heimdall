import { asFetchError, fetchErrorStatus } from './fetchError'

/**
 * Messages for generic template (`/api/v1/templates`) write failures. Template codes are unique
 * across an organisation's own templates and the shared (global) ones, so a 409 on a code does not
 * mean "exists in my list": the clash may be a global template.
 */
export function genericTemplateErrorMessage(caught: unknown, fallback: string): string {
  const e = asFetchError(caught)
  const status = fetchErrorStatus(caught)
  const backend: string | undefined = e.data?.error || e.data?.message
  if (status === 409) {
    const code = /code '([^']+)'/.exec(backend ?? '')?.[1]
    if (code || /already exists/i.test(backend ?? '')) {
      return `The code ${code ? `'${code}' ` : ''}is already used by a template of your organisation or by a shared (global) template. Choose another code.`
    }
    return backend || 'The template conflicts with an existing one.'
  }
  return backend || e.message || fallback
}
