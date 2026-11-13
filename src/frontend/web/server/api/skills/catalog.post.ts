import { defineEventHandler, readBody, createError } from 'h3'
import { componentsAndDelegationsStore } from '../../utils/componentsAndDelegationsStore'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'SkillsManagement')
  const body = await readBody(event)
  if (!body.code || !body.name) {
    throw createError({ statusCode: 400, message: 'code and name are required.' })
  }
  return componentsAndDelegationsStore.createSkillDefinition(body)
})
