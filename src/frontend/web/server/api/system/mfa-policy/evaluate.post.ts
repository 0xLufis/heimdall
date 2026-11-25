import { defineEventHandler, readBody } from 'h3'
import { evaluateMfa } from '../../../utils/mfaPolicyStore'

export default defineEventHandler(async (event) => {
  const body = await readBody(event)
  return evaluateMfa(body)
})
