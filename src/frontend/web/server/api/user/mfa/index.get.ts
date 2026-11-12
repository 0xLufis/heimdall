import { defineEventHandler, getQuery } from 'h3'
import { getUserMfaState } from '../../../utils/userMfaStore'
import { requireMfaCaller } from '../../../utils/mfaCaller'

export default defineEventHandler(async (event) => {
  const query = getQuery(event)
  const user = await requireMfaCaller(event, query.userId)
  return getUserMfaState(user.id)
})
