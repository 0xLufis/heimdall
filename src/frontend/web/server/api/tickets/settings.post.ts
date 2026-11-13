import { defineEventHandler, readBody } from 'h3'
import { updateTicketSettings } from '../../utils/ticketsStore'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'FunctionalSettingsManagement')
  const body = await readBody(event) || {}
  const updated = updateTicketSettings(body)
  return {
    success: true,
    settings: updated
  }
})
