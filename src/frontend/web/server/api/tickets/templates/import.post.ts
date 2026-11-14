import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'
import { TICKET_TEMPLATE_SEED } from '../../../utils/ticketTemplateSeed'
import { MAX_TICKET_TEMPLATE_IMPORT, ticketTemplateBody } from '../../../utils/ticketTemplatesBackend'
import { isGuid } from '../../../utils/ticketsStore'

/**
 * Imports templates into the caller's organisation (backend upsert by definition id, error code, then
 * numeric code; at most 1000): the body's `templates`, or with `{ seed: true }` the standard catalogue the
 * BFF used to hold in memory. Changed definitions get a new version and the catalog a new revision.
 * Answers the backend's `{ created, updated, unchanged, rejected, catalogRevision }`.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'FunctionalSettingsManagement')
  const body = await readBody(event).catch(() => null)
  const list: unknown[] = body?.seed === true ? TICKET_TEMPLATE_SEED : Array.isArray(body?.templates) ? body.templates : Array.isArray(body) ? body : []
  if (list.length === 0) throw createError({ statusCode: 400, statusMessage: 'No templates to import (send { templates: [...] } or { seed: true }).' })
  if (list.length > MAX_TICKET_TEMPLATE_IMPORT) throw createError({ statusCode: 400, statusMessage: `At most ${MAX_TICKET_TEMPLATE_IMPORT} templates per import.` })
  return backendFetch(event, 'ticket-templates/import', { method: 'POST', body: list.map((t) => {
    const raw = t as Record<string, unknown>
    // A template exported from this catalog keeps its identity, so a renamed entry is a rename, not a new definition.
    return { ...(isGuid(raw.id) ? { id: raw.id } : {}), ...ticketTemplateBody(raw) }
  }) })
})
