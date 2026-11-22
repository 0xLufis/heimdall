import { defineEventHandler, readBody, createError } from 'h3'
import { getUserCopiaKey } from '../../../utils/copiaUserKeyStore'
import { requireSelf } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'

/**
 * Pushes a pending sync to Copia as the signed-in user, with that user's own Copia key (Copia ToS:
 * every push is attributed to the individual who authorised it - never another user's key).
 */
export default defineEventHandler(async (event) => {
  const body = (await readBody(event).catch(() => null)) || (event as any)._body || (event.node?.req as any)?.body
  const syncId = body?.syncId
  const caller = await requireSelf(event, body?.userId, 'Copia pushes')
  const userId = caller.id
  const userEmail = caller.email || 'unknown@heimdall.local'
  const userDisplayName = caller.name || caller.email || caller.id

  if (!syncId) {
    throw createError({
      statusCode: 400,
      statusMessage: 'Missing required field: syncId.'
    })
  }

  // Obtain user-specific key (from request or securely stored user profile)
  const userApiKey = (body?.apiKey || getUserCopiaKey(userId) || '').trim()

  if (!userApiKey) {
    throw createError({
      statusCode: 400,
      statusMessage: 'EULA Compliance Violation: A user-specific Copia API key must be provided. Automated service accounts or user pooling are prohibited by Copia licensing terms.'
    })
  }

  if (
    userApiKey.toLowerCase() === 'service-user' ||
    userApiKey.toLowerCase() === 'heimdall-probe' ||
    userApiKey.toLowerCase().startsWith('shared-')
  ) {
    throw createError({
      statusCode: 400,
      statusMessage: 'EULA Compliance Violation: Generic service account keys or shared keys cannot be used for Copia Cloud synchronization.'
    })
  }

  // A refused or failed backend call is answered as such (backendFetch: 4xx with the backend's
  // message, 502 / 504 otherwise); a sync that did not happen is never reported as done.
  return await backendFetch(event, 'copia/sync-cloud', {
    method: 'POST',
    body: {
      syncId,
      userApiKey,
      userEmail,
      userDisplayName
    }
  })
})
