import { defineEventHandler, readBody, createError, getRouterParam } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendBaseUrl, backendAuthHeaders } from '../../../utils/backendProxy'
import { validateStationModelUrl } from '../../../../app/utils/stationModelUrl'

/**
 * Links a station's 3D model (`{ model3dUrl: "/models/op20.glb" | null }`) through the backend
 * (`PUT /api/v1/Machine/{id}/model-3d`, stored as `metadata.model3dUrl`). Same-origin glTF paths
 * only (the viewer refuses anything else). A backend without that endpoint answers 501 here.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'EndpointConfigManagement')
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Station identifier is required.' })
  const body = await readBody(event).catch(() => null)
  const check = validateStationModelUrl(body?.model3dUrl)
  if (!check.ok) throw createError({ statusCode: 400, statusMessage: check.error })

  const url: string = `${backendBaseUrl()}/api/v1/Machine/${encodeURIComponent(id)}/model-3d`
  try {
    return await $fetch<unknown>(url, {
      method: 'PUT',
      headers: await backendAuthHeaders(event),
      body: { model3dUrl: check.value },
      timeout: 10000
    }) ?? { model3dUrl: check.value }
  } catch (err: any) {
    const status = err?.response?.status ?? err?.statusCode
    // An unknown route answers 404 / 405 without an ApiError body: this backend cannot store the link yet.
    if ((status === 404 || status === 405) && !err?.data?.code && !err?.data?.message) {
      throw createError({ statusCode: 501, statusMessage: 'This backend cannot store a station\'s 3D model link yet (PUT /api/v1/Machine/{id}/model-3d).' })
    }
    if (status && status < 500) throw createError({ statusCode: status, statusMessage: err?.data?.message || 'The backend refused the model link.' })
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is currently unavailable.' })
  }
})
