import { defineEventHandler, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'
import { isGuid } from '../../../utils/ticketsStore'

/** Deletes a station's uploaded model (the backend also clears its `model3dUrl`). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'EndpointConfigManagement')
  const id = event.context.params?.id
  if (!isGuid(id)) throw createError({ statusCode: 404, statusMessage: 'Station not found.' })
  await backendFetch(event, `machine/${id}/model`, { method: 'DELETE' })
  return { success: true }
})
