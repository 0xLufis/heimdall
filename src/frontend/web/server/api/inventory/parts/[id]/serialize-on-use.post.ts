import { defineEventHandler, createError } from 'h3'
import { requirePolicy } from '../../../../utils/authz'

/** Splitting a serialized unit off bulk stock has no backend endpoint yet. */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  throw createError({ statusCode: 501, statusMessage: 'Serialize-on-use is not available: the inventory backend has no endpoint for it yet.' })
})
