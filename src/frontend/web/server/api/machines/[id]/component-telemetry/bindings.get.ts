import { defineEventHandler, createError } from 'h3'
import { backendFetch } from '../../../../utils/backendFetch'
import { isGuid } from '../../../../utils/ticketsStore'

/** The station's component ← metric bindings (without values). */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!isGuid(id)) throw createError({ statusCode: 404, statusMessage: 'Station not found.' })
  return backendFetch(event, `machine/${id}/component-telemetry/bindings`)
})
