import { defineEventHandler } from 'h3'
import { requireUser } from '../../../utils/authz'
import { proxyToBackend } from '../../../utils/backendProxy'

/**
 * Approves or revokes an OU for host ingestion. The backend records the caller as approver and requires ItAdministration (honouring the pseudo-IT-admin delegation).
 * Proxied to `/api/v1/activedirectory/ous/approve` with the caller's session headers
 * (`proxyToBackend`); anonymous callers get 401 outside explicit dev mode.
 */
export default defineEventHandler(async (event) => {
  await requireUser(event)
  return proxyToBackend(event, 'v1/activedirectory', 'ous/approve', 'ActiveDirectoryProxy')
})
