import { defineEventHandler } from 'h3'
import { requireUser } from '../../utils/authz'
import { proxyToBackend } from '../../utils/backendProxy'

/**
 * Imports hosts; the backend refuses hosts of OUs not approved for read_write.
 * Proxied to `/api/v1/activedirectory/import-hosts` with the caller's session headers
 * (`proxyToBackend`); anonymous callers get 401 outside explicit dev mode.
 */
export default defineEventHandler(async (event) => {
  await requireUser(event)
  return proxyToBackend(event, 'v1/activedirectory', 'import-hosts', 'ActiveDirectoryProxy')
})
