import { defineEventHandler } from 'h3'
import { backendFetch } from '../../../utils/backendFetch'

/**
 * Copia cloud syncs waiting for an engineer's personal API key: `GET /api/v1/copia/pending-syncs` as
 * the caller. The backend scopes the list to the caller's organisation (records without one: platform
 * administrators only) and bounds it. A refused or failed backend call is answered as such
 * (backendFetch: 4xx with the backend's message, 502 / 504 otherwise); no sample record is invented.
 */
export default defineEventHandler(async (event) => {
  const records = await backendFetch<unknown[]>(event, 'copia/pending-syncs')
  const pendingSyncs = Array.isArray(records) ? records : []
  return { pendingSyncs, total: pendingSyncs.length }
})
