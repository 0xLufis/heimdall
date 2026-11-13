import { defineEventHandler, getRouterParam, createError } from 'h3'
import { componentsAndDelegationsStore } from '../../../utils/componentsAndDelegationsStore'
import { requirePolicy } from '../../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SkillsManagement')
  const id = getRouterParam(event, 'id')
  if (!id) {
    throw createError({ statusCode: 400, message: 'Personnel Skill ID is required.' })
  }
  const deleted = componentsAndDelegationsStore.removeSkillFromUser(id)
  return { success: deleted }
})
