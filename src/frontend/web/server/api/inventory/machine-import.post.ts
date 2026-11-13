import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../utils/authz'
import { backendFetch } from '../../utils/backendFetch'
import { isBackendId } from '../../utils/inventoryBackend'
import {
  buildMachineImportRequest,
  countImportParts,
  MACHINE_IMPORT_MAX_DOCUMENT_CHARS,
  MACHINE_IMPORT_MAX_PARTS,
  MACHINE_IMPORT_TIMEOUT_MS,
  parseMachineDocument,
  type MachineImportResult
} from '../../utils/machineDocumentImport'

/**
 * Machine document import (ChatGPT / LLM JSON, BOM text) into the backend inventory:
 * `POST /api/v1/inventory/machine-import` as the caller (its organisation).
 *
 * Body: `{ machine: { externalId, machineId?, name, customIdentifier?, machineType?, serialNumber?, plantId? },
 * rawContent | parsedItems, source?, dryRun? }`. The BFF parses the document and maps it to parts
 * and children with stable external ids (server/utils/machineDocumentImport.ts); the backend creates
 * or updates the machine and its parts by external id. `machineId` targets an existing machine
 * instead (one created in Heimdall has no external id: it adopts `externalId`; `name` may be empty
 * to keep its name). `dryRun: true` answers the same result (Create / Update / Unchanged per machine
 * and part, `matchedBy`, `externalIdAdopted`) without writing: the modal's preview step.
 * Backend 400 (invalid import, conflicting items), 404 (machine not in the organisation) and 409
 * (machine has another external id) keep their status and details.
 *
 * Size and time: one request is one machine. A document over {@link MACHINE_IMPORT_MAX_DOCUMENT_CHARS}
 * characters or with more than {@link MACHINE_IMPORT_MAX_PARTS} parts (children included, the backend's
 * per-machine limit) is refused with 413 before the backend is called; split it into several imports.
 * Within those limits the backend writes everything in one transaction, which can take longer than the
 * default backend timeout, so this call waits up to {@link MACHINE_IMPORT_TIMEOUT_MS} (504 after).
 * Batching in the BFF was not chosen: it would break the all-or-nothing import and the dry-run preview.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const body = await readBody(event).catch(() => null)
  if (!body || typeof body !== 'object') {
    throw createError({ statusCode: 400, statusMessage: 'Request payload is required.' })
  }

  const machine = body.machine && typeof body.machine === 'object' ? body.machine : null
  const externalId = typeof machine?.externalId === 'string' ? machine.externalId.trim() : ''
  const name = typeof machine?.name === 'string' ? machine.name.trim() : ''
  const machineId = typeof machine?.machineId === 'string' && machine.machineId.trim() ? machine.machineId.trim() : undefined
  if (machineId && !isBackendId(machineId)) {
    throw createError({ statusCode: 400, statusMessage: 'machine.machineId must be the id of an existing machine.' })
  }
  if (!externalId || (!name && !machineId)) {
    throw createError({ statusCode: 400, statusMessage: 'machine.externalId and machine.name (or machine.machineId) are required: the backend imports machines by their external id.' })
  }

  const rawContent = typeof body.rawContent === 'string' ? body.rawContent : ''
  if (rawContent.length > MACHINE_IMPORT_MAX_DOCUMENT_CHARS) {
    throw createError({ statusCode: 413, statusMessage: `The document has ${rawContent.length} characters; one import takes at most ${MACHINE_IMPORT_MAX_DOCUMENT_CHARS}. Split it into several imports.` })
  }
  const items = Array.isArray(body.parsedItems) && body.parsedItems.length > 0
    ? body.parsedItems
    : parseMachineDocument(rawContent)
  if (items.length === 0) {
    throw createError({ statusCode: 400, statusMessage: 'No parts could be read from the document (ChatGPT / JSON parts list or BOM lines "name | manufacturer | quantity | location").' })
  }

  const request = buildMachineImportRequest({
    machine: { ...machine, externalId, machineId, name },
    items,
    source: body.source,
    dryRun: body.dryRun === true
  })
  const partCount = countImportParts(request.machines[0]!.parts)
  if (partCount > MACHINE_IMPORT_MAX_PARTS) {
    throw createError({ statusCode: 413, statusMessage: `The document lists ${partCount} parts (children included); one machine import takes at most ${MACHINE_IMPORT_MAX_PARTS}. Split it into several imports.` })
  }
  const result = await backendFetch<MachineImportResult>(event, 'inventory/machine-import', { method: 'POST', body: request, timeoutMs: MACHINE_IMPORT_TIMEOUT_MS })
  return { success: true, partCount, ...result }
})
