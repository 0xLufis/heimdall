import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'

/** The automation keys of the caller's organisation (all for platform administrators), from the backend. */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ItAdministration')
  return backendFetch<unknown[]>(event, 'automation-api-keys')
})
