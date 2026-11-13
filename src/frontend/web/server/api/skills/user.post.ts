import { defineEventHandler, readBody, createError } from 'h3'
import { componentsAndDelegationsStore } from '../../utils/componentsAndDelegationsStore'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SkillsManagement')
  const body = await readBody(event)
  if (!body.userId || !body.skillId) {
    throw createError({ statusCode: 400, message: 'userId and skillId are required.' })
  }
  return componentsAndDelegationsStore.assignSkillToUser(body)
})
