import { defineEventHandler, createError, getHeader } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { proxyToBackend } from '../../../utils/backendProxy'
import { isGuid } from '../../../utils/ticketsStore'
import { MAX_STATION_MODEL_BYTES } from '../../../../app/utils/stationModelUrl'

/**
 * Uploads (replaces) a station's 3D model: multipart `file` (.glb / .gltf / .stl, 50 MB), streamed to
 * `PUT /api/v1/machine/{id}/model` as the caller (EndpointConfigManagement). The backend stores it
 * and points the station's `model3dUrl` at it.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'EndpointConfigManagement')
  const id = event.context.params?.id
  if (!isGuid(id)) throw createError({ statusCode: 404, statusMessage: 'Station not found.' })
  if (!(getHeader(event, 'content-type') || '').toLowerCase().startsWith('multipart/form-data')) {
    throw createError({ statusCode: 415, statusMessage: 'Send the model as multipart/form-data, field \'file\'.' })
  }
  if (Number(getHeader(event, 'content-length') || 0) > MAX_STATION_MODEL_BYTES + 64 * 1024) {
    throw createError({ statusCode: 413, statusMessage: 'Station models are limited to 50 MB.' })
  }
  // The same limit for a chunked upload: proxyToBackend streams the body and cuts it there.
  return proxyToBackend(event, 'v1', `machine/${id}/model`, 'StationModel', MAX_STATION_MODEL_BYTES + 64 * 1024)
})
