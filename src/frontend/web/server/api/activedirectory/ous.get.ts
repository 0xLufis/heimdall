import { defineEventHandler } from 'h3'
import { requireUser } from '../../utils/authz'
import { proxyToBackend } from '../../utils/backendProxy'

/**
 * Lists the directory OUs with their approval state (backend `ad_ou_governances`).
 * Proxied to `/api/v1/activedirectory/ous` with the caller's session headers
 * (`proxyToBackend`); anonymous callers get 401 outside explicit dev mode.
 */
export default defineEventHandler(async (event) => {
  await requireUser(event)
  return proxyToBackend(event, 'v1/activedirectory', 'ous', 'ActiveDirectoryProxy')
})
