import { defineEventHandler, createError } from 'h3'
import { proxyToBackend } from '../../../utils/backendProxy'
import { isGuid } from '../../../utils/ticketsStore'

/** A station's uploaded 3D model, streamed from the backend as the caller (what the 3D twin loads). */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!isGuid(id)) throw createError({ statusCode: 404, statusMessage: 'Station not found.' })
  return proxyToBackend(event, 'v1', `machine/${id}/model`, 'StationModel')
})
