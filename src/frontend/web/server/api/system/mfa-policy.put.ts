import { defineEventHandler, readBody } from 'h3'
import { updateMfaPolicy } from '../../utils/mfaPolicyStore'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SystemAdministration')
  const body = await readBody(event)
  return updateMfaPolicy(body)
})
