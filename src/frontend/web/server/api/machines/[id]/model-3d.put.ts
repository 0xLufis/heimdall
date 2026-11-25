import { defineEventHandler, readBody, createError, getRouterParam } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'
import { validateStationModelUrl } from '../../../../app/utils/stationModelUrl'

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

  const res = await backendFetch<unknown>(event, `machine/${encodeURIComponent(id)}/model-3d`, {
    method: 'PUT',
    body: { model3dUrl: check.value },
    rejectedMessage: 'The backend refused the model link.'
  })
  return res ?? { model3dUrl: check.value }
})
