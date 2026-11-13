import { defineEventHandler, readBody, getQuery, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { importPartsCatalogue } from '../../../utils/partsCatalogueBackend'
import { partsCatalogueSeed } from '../../../utils/partsCatalogueSeed'

/**
 * Imports parts-catalogue entries into the caller's organisation (backend upsert by id; platform
 * administrators may name `?organizationId=`, none = shared): the body's `suppliers`, `templates`,
 * `sparePartsPolicies`, or with `{ seed: true }` the catalogue the BFF used to seed in memory.
 * ComponentManagement. Answers the backend's created / updated counts and rejected entries.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const body = await readBody(event).catch(() => null)
  const payload = body?.seed === true
    ? partsCatalogueSeed()
    : { suppliers: body?.suppliers, templates: body?.templates, sparePartsPolicies: body?.sparePartsPolicies }
  if (![payload.suppliers, payload.templates, payload.sparePartsPolicies].some(l => Array.isArray(l) && l.length > 0)) {
    throw createError({ statusCode: 400, statusMessage: 'Nothing to import (send suppliers / templates / sparePartsPolicies, or { seed: true }).' })
  }
  const organizationId = typeof getQuery(event).organizationId === 'string' ? String(getQuery(event).organizationId) : undefined
  return importPartsCatalogue(event, payload, organizationId)
})
