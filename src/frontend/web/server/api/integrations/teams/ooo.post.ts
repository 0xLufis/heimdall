import { defineEventHandler, readBody, createError } from 'h3'
import { toggleSimulatedOoo, getTeamsOooStatuses } from '../../../utils/technicianRulesStore'
import { requireUser } from '../../../utils/authz'
import { roleSatisfies } from '../../../../app/utils/roles'

/** Sets a technician's (simulated) Teams out-of-office flag: your own, or anyone's with DelegationManagement. */
export default defineEventHandler(async (event) => {
  const caller = await requireUser(event)
  const body = await readBody(event)
  if (!body.userId && !body.id) {
    throw createError({ statusCode: 400, message: 'userId is required' })
  }
  const uid = String(body.userId || body.id)
  if (uid !== caller.id && !roleSatisfies(caller.role, 'DelegationManagement')) {
    throw createError({ statusCode: 403, statusMessage: 'Forbidden: changing another person\'s out-of-office status requires the DelegationManagement policy.' })
  }
  toggleSimulatedOoo(uid, Boolean(body.isOutOfOffice))
  return {
    devMode: true,
    statuses: getTeamsOooStatuses()
  }
})
