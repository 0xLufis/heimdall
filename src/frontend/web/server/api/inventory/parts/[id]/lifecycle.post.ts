import { defineEventHandler, createError } from 'h3'
import { requirePolicy } from '../../../../utils/authz'

/** Lifecycle transitions (in machine / removed / donor / scrap) have no backend endpoint yet. */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  throw createError({ statusCode: 501, statusMessage: 'Lifecycle transitions are not available: the inventory backend has no lifecycle endpoint yet.' })
})
