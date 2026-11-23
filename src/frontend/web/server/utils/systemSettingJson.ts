import { defineEventHandler, readBody, getMethod, createError } from 'h3'
import { backendAuthHeaders } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'
import { asFetchError } from '../../app/utils/fetchError'

/** Shape of the backend's `GET/PUT /api/v1/SystemSettings/{key}` response. */
interface SystemSettingResponse {
  valueJson?: string
}

/**
 * A BFF route holding one JSON document in a backend system setting (`/api/v1/SystemSettings/{key}`,
 * SystemAdministration), called as the caller (session bearer and organisation only).
 * - GET answers the parsed document, or `emptyValue` when the setting is unset, unparsable or the
 *   backend refuses / is unreachable (the pages treat it as "nothing configured yet").
 * - PUT / POST stores the request body (a JSON string as is, anything else serialised) and answers
 *   `{ success: true, res }`, or `{ success: false, error }` with `saveError` when the backend gave no message.
 * - Other methods are a 405.
 */
export function systemSettingJsonHandler(key: string, emptyValue: unknown, saveError: string) {
  const url = () => `${backendBaseUrl()}/api/v1/SystemSettings/${key}`
  return defineEventHandler(async (event) => {
    const method = getMethod(event)
    const headers = await backendAuthHeaders(event)

    if (method === 'GET') {
      try {
        const res: SystemSettingResponse | null = await $fetch<SystemSettingResponse>(url(), { headers })
        if (!res?.valueJson) return emptyValue
        try {
          return JSON.parse(res.valueJson)
        } catch {
          return emptyValue
        }
      } catch {
        return emptyValue
      }
    }

    if (method === 'PUT' || method === 'POST') {
      try {
        const body = await readBody(event)
        const valueJson = typeof body === 'string' ? body : JSON.stringify(body)
        const res: SystemSettingResponse | null = await $fetch<SystemSettingResponse>(url(), {
          method: 'PUT',
          headers,
          body: { valueJson }
        })
        return { success: true, res }
      } catch (caught) {
        return { success: false, error: asFetchError(caught).message || saveError }
      }
    }

    throw createError({ statusCode: 405, statusMessage: 'Method Not Allowed' })
  })
}
