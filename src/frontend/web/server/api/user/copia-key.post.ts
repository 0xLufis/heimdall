import { defineEventHandler, readBody, createError } from 'h3'
import { setUserCopiaKey, clearUserCopiaKey, maskApiKey } from '../../utils/copiaUserKeyStore'
import { requireSelf } from '../../utils/authz'
import { asFetchError } from '../../../app/utils/fetchError'

/** Stores or clears the signed-in user's personal Copia API key. Own account only. */
export default defineEventHandler(async (event) => {
  const body = (await readBody(event).catch(() => null)) || (event as any)._body || (event.node?.req as any)?.body

  const { id: userId } = await requireSelf(event, body?.userId, 'The Copia API key')
  const apiKey = (body?.apiKey || '').trim()

  if (body?.action === 'clear' || !apiKey) {
    clearUserCopiaKey(userId)
    return {
      success: true,
      hasKey: false,
      message: 'Personal Copia API key removed.'
    }
  }

  try {
    setUserCopiaKey(userId, apiKey)
    return {
      success: true,
      hasKey: true,
      maskedKey: maskApiKey(apiKey),
      message: 'Personal Copia API key saved securely. Ready for EULA-compliant cloud sync.'
    }
  } catch (caught) {
    const err = asFetchError(caught)
    throw createError({
      statusCode: 400,
      statusMessage: err.message
    })
  }
})
