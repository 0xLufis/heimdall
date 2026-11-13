import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'

export default defineEventHandler(async (event) => {
  // Minting an automation key hands out write access to security-group mappings. The backend binds
  // the key to the caller's active organisation (platform administrators may leave it unbound),
  // validates the scopes and stores only the hash.
  await requirePolicy(event, 'ItAdministration')
  const body = await readBody(event)
  const name = typeof body?.name === 'string' ? body.name.trim() : ''
  if (!name) {
    throw createError({ statusCode: 400, statusMessage: 'API Key name is required.' })
  }

  const created = await backendFetch<{ apiKey: unknown; rawKey: string }>(event, 'automation-api-keys', {
    method: 'POST',
    body: {
      name,
      description: typeof body.description === 'string' ? body.description.trim() || null : null,
      systemType: typeof body.systemType === 'string' ? body.systemType : 'Custom',
      scopes: Array.isArray(body.scopes) ? body.scopes.filter((s: unknown) => typeof s === 'string') : null,
      organizationId: typeof body.organizationId === 'string' ? body.organizationId.trim() || null : null,
      expiresInDays: typeof body.expiresInDays === 'number' ? body.expiresInDays : null
    }
  })

  return {
    success: true,
    apiKey: created.apiKey,
    rawKey: created.rawKey, // Returned only once upon creation
    message: 'API Key generated successfully. Copy the secret key now; it cannot be viewed again.'
  }
})
