import { defineEventHandler, getQuery } from 'h3'
import { getUserCopiaKey, maskApiKey } from '../../utils/copiaUserKeyStore'
import { requireSelf } from '../../utils/authz'

/** Whether the signed-in user stored a personal Copia API key (masked). Own account only. */
export default defineEventHandler(async (event) => {
  const { id: userId } = await requireSelf(event, getQuery(event).userId, 'The Copia API key')

  const key = getUserCopiaKey(userId)
  return {
    hasKey: Boolean(key),
    maskedKey: key ? maskApiKey(key) : null
  }
})
