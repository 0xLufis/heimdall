import { defineEventHandler, readBody, getMethod, createError } from 'h3'
import { backendFetch } from './backendFetch'

/** Shape of the backend's `GET/PUT /api/v1/SystemSettings/{key}` response. */
interface SystemSettingResponse {
  valueJson?: string
}

/**
 * A BFF route holding one JSON document in a backend system setting (`/api/v1/SystemSettings/{key}`,
 * SystemAdministration), called as the caller (`backendFetch`: session bearer and organisation only, 401 without a
 * session).
 * - GET answers the parsed document, or `emptyValue` when the setting is unset (the backend answers `{}` then)
 *   or its stored value is not JSON.
 * - PUT / POST stores the request body (a JSON string as is, anything else serialised) and answers
 *   `{ success: true, res }` once the backend has stored it.
 * - Backend refusals (401, 403, ...) and failures are thrown like every backend call (`backendError`): a refusal is
 *   never answered as "nothing configured", a failed save never as `200 { success: false }`.
 * - Other methods are a 405.
 */
export function systemSettingJsonHandler(key: string, emptyValue: unknown, saveError: string) {
  const path = `SystemSettings/${key}`
  return defineEventHandler(async (event) => {
    const method = getMethod(event)
    if (method === 'GET') {
      const res = await backendFetch<SystemSettingResponse | null>(event, path)
      if (!res?.valueJson) return emptyValue
      try {
        const parsed: unknown = JSON.parse(res.valueJson)
        // The backend's answer for a setting that was never saved.
        const unset = parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed) && Object.keys(parsed).length === 0
        return unset ? emptyValue : parsed
      } catch {
        console.warn(`[systemSetting] ${key} does not hold JSON; answering it as unset`)
        return emptyValue
      }
    }

    if (method === 'PUT' || method === 'POST') {
      const body = await readBody(event)
      const valueJson = typeof body === 'string' ? body : JSON.stringify(body)
      const res = await backendFetch<SystemSettingResponse>(event, path, {
        method: 'PUT',
        body: { valueJson },
        rejectedMessage: saveError,
        unavailableMessage: `${saveError}: the Heimdall backend is unavailable.`
      })
      return { success: true, res }
    }

    throw createError({ statusCode: 405, statusMessage: 'Method Not Allowed' })
  })
}
