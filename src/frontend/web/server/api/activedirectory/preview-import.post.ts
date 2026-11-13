import { defineEventHandler } from 'h3'
import { requireUser } from '../../utils/authz'
import { proxyToBackend } from '../../utils/backendProxy'

/**
 * Previews host names and tags of an AD import.
 * Proxied to `/api/v1/activedirectory/preview-import` with the caller's session headers
 * (`proxyToBackend`); anonymous callers get 401 outside explicit dev mode.
 */
export default defineEventHandler(async (event) => {
  await requireUser(event)
  return proxyToBackend(event, 'v1/activedirectory', 'preview-import', 'ActiveDirectoryProxy')
})
