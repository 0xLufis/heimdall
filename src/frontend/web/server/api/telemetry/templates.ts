import { defineEventHandler, readBody, getMethod, createError } from 'h3'
import { backendAuthHeaders } from '../../utils/backendProxy'
import { backendBaseUrl } from '../../utils/backendBaseUrl'
import { asFetchError } from '../../../app/utils/fetchError'

/** Shape of the backend's `GET/PUT /api/v1/SystemSettings/{key}` response. */
interface SystemSettingResponse {
  valueJson?: string
}

export default defineEventHandler(async (event) => {
  const method = getMethod(event)
  // Backend SystemSettings (SystemAdministration) as the caller: session bearer and organisation only.
  const backendBase = backendBaseUrl()
  const headers = await backendAuthHeaders(event)

  if (method === 'GET') {
    try {
      const res: SystemSettingResponse | null = await $fetch<SystemSettingResponse>(`${backendBase}/api/v1/SystemSettings/TelemetryTemplates`, {
        headers
      })
      if (res && res.valueJson) {
        try {
          const parsed = JSON.parse(res.valueJson)
          return parsed
        } catch {
          return []
        }
      }
      return []
    } catch {
      return []
    }
  }

  if (method === 'PUT' || method === 'POST') {
    try {
      const body = await readBody(event)
      const valueJson = typeof body === 'string' ? body : JSON.stringify(body)
      const res: SystemSettingResponse | null = await $fetch<SystemSettingResponse>(`${backendBase}/api/v1/SystemSettings/TelemetryTemplates`, {
        method: 'PUT',
        headers,
        body: {
          valueJson
        }
      })
      return { success: true, res }
    } catch (caught) {
      const e = asFetchError(caught)
      return { success: false, error: e?.message || 'Failed to save telemetry templates' }
    }
  }

  throw createError({ statusCode: 405, statusMessage: 'Method Not Allowed' })
})
