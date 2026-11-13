import { defineEventHandler, readBody, createError, getRouterParam } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendAuthHeaders } from '../../../utils/backendProxy'
import { backendBaseUrl } from '../../../utils/backendBaseUrl'
import { validateStationModelUrl } from '../../../../app/utils/stationModelUrl'
import { asFetchError } from '../../../../app/utils/fetchError'

/**
 * Links a station's 3D model (`{ model3dUrl: "/models/op20.glb" | null }`) through the backend
 * (`PUT /api/v1/machine/{id}/model-3d`, stored as `metadata.model3dUrl`; EndpointConfigManagement).
 * Same-origin glTF paths or a stored model's content path only (the viewer refuses anything else).
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'EndpointConfigManagement')
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Station identifier is required.' })
  const body = await readBody(event).catch(() => null)
  const check = validateStationModelUrl(body?.model3dUrl)
  if (!check.ok) throw createError({ statusCode: 400, statusMessage: check.error })

  const url: string = `${backendBaseUrl()}/api/v1/machine/${encodeURIComponent(id)}/model-3d`
  try {
    return await $fetch<unknown>(url, {
      method: 'PUT',
      headers: await backendAuthHeaders(event),
      body: { model3dUrl: check.value },
      timeout: 10000
    }) ?? { model3dUrl: check.value }
  } catch (caught) {
    const err = asFetchError(caught)
    const status = err?.response?.status ?? err?.statusCode
    if (status && status < 500) throw createError({ statusCode: status, statusMessage: err?.data?.message || 'The backend refused the model link.' })
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is currently unavailable.' })
  }
})
