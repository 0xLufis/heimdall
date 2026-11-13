import { defineEventHandler, createError } from 'h3'
import { backendFetch } from '../../../../utils/backendFetch'
import { isGuid } from '../../../../utils/ticketsStore'
import { stationModelContentPath } from '../../../../../app/utils/stationModelUrl'
import { asFetchError } from '../../../../../app/utils/fetchError'

/** The uploaded model's metadata (`StoredFileDto`, url on the BFF), or `{ model: null }` without one. */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!isGuid(id)) throw createError({ statusCode: 404, statusMessage: 'Station not found.' })
  try {
    const info = await backendFetch<Record<string, unknown>>(event, `machine/${id}/model/info`)
    return { model: { ...info, url: stationModelContentPath(id) } }
  } catch (caught) {
    const err = asFetchError(caught)
    // 404 with an ApiError body: the station is unknown; without one: no model uploaded.
    if (err?.statusCode === 404 && !err?.data?.code && !err?.data?.message) return { model: null }
    throw caught
  }
})
