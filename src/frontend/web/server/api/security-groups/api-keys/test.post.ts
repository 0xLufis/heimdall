import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'

/** Checks a raw key (and optionally a scope) against the backend without calling an automation endpoint. */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ItAdministration')
  const body = await readBody(event)
  const rawKey = body?.rawKey || body?.apiKey
  if (!rawKey || typeof rawKey !== 'string') {
    throw createError({ statusCode: 400, statusMessage: 'rawKey is required to test API key authentication.' })
  }
  return backendFetch<{ valid: boolean; message: string; key?: unknown }>(event, 'automation-api-keys/verify', {
    method: 'POST',
    body: { rawKey, requiredScope: typeof body?.requiredScope === 'string' ? body.requiredScope : null }
  })
})
