/**
 * Ticket (error) templates are stored by the backend (`/api/v1/ticket-templates`, GUID ids,
 * organisation-scoped; writes FunctionalSettingsManagement). The BFF routes pass requests through
 * as the caller; this module shapes the body.
 */

/** Most templates one import may carry (backend `TicketTemplateController.MaxImportCount`). */
export const MAX_TICKET_TEMPLATE_IMPORT = 1000

const list = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : [])
const text = (v: unknown): string | undefined => (typeof v === 'string' ? v : undefined)

/**
 * The editable fields the backend's `TicketErrorTemplateDto` binds (no id: it is in the path or
 * assigned; `organizationId` only matters for platform administrators and is passed on as sent).
 * New templates always start in Open.
 */
export function ticketTemplateBody(t: Record<string, unknown>): Record<string, unknown> {
  const fb = t.sampleFbState as Record<string, unknown> | undefined
  return {
    category: text(t.category) ?? 'Error',
    errorGroup: text(t.errorGroup) ?? 'General',
    errorCode: (text(t.errorCode) ?? '').trim(),
    // Optional PLC error number; the backend versions the definition when it (or the name) changes.
    numericCode: Number.isInteger(t.numericCode) && (t.numericCode as number) >= 0 ? t.numericCode : null,
    shortDescription: (text(t.shortDescription) ?? '').trim(),
    detailedDescription: (text(t.detailedDescription) ?? '').trim(),
    targetKanbanState: 'Open',
    externalEscalationTarget: text(t.externalEscalationTarget),
    defaultTags: list(t.defaultTags),
    sampleFbState: fb && typeof fb.blockName === 'string'
      ? { blockName: fb.blockName, state: text(fb.state) ?? 'FAULT', subState: text(fb.subState), errorCode: text(fb.errorCode) }
      : undefined,
    sampleTelemetryKeys: list(t.sampleTelemetryKeys),
    affectedMachineTypes: list(t.affectedMachineTypes),
    assignedTechnologies: list(t.assignedTechnologies),
    assignedMachineGroups: list(t.assignedMachineGroups),
    assignedMachineIds: list(t.assignedMachineIds),
    ...(typeof t.organizationId === 'string' ? { organizationId: t.organizationId } : {})
  }
}
