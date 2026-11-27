import { currentAppLocale, translate, type MessageKey } from '~/composables/useAppI18n'

/**
 * Organisation-owned rows (`organizationId`; null = a global, platform-owned row). Tenants see global
 * rows read-only: the backend answers 403 when a tenant changes or deletes one (Lua scripts,
 * delegation and component recipes, technician rules, absences, personnel groups, OU certificate
 * rules, AD approvals). Holders of plant-wide access (`hasPlantWideAccess`: platform
 * administrators and the plant director) change the plant-data ones; the PKI and directory rows
 * (OU certificate rules, AD approvals) stay with platform administrators (`isPlatformAdminRole`).
 */
export interface OrganizationOwnedRow {
  organizationId?: string | null
}

/** True when the row is a global one (`organizationId` null, undefined or empty). */
export function isGlobalRow(row: OrganizationOwnedRow | null | undefined): boolean {
  return !!row && (row.organizationId === null || row.organizationId === undefined || row.organizationId === '')
}

/**
 * True when a tenant-scoped row is a global one (`organizationId` null) that only platform
 * administrators may change; tenants see it read-only.
 */
export function isGlobalRowReadOnly(row: OrganizationOwnedRow | null | undefined, platformAdmin: boolean): boolean {
  return !platformAdmin && isGlobalRow(row)
}

/**
 * `{ organizationId }` of a raw API row (camel or PascalCase), or nothing when the row does not carry the field.
 * Mappers spread it, so a mapped row keeps its organisation (null = shared) and a row that never had one stays
 * without it ({@link rowChangeRefusal} then treats it as shared: fail closed).
 */
export function organizationIdOf(raw: unknown): { organizationId?: string | null } {
  if (!raw || typeof raw !== 'object') return {}
  const r = raw as Record<string, unknown>
  const value = r.organizationId !== undefined ? r.organizationId : r.OrganizationId
  if (value === undefined) return {}
  return { organizationId: typeof value === 'string' ? value : null }
}

/** The kinds of shared (organisation-less) rows the plant-data pages lock, for the reason text. */
export type SharedRowKind = 'ticket' | 'part' | 'station' | 'client PC' | 'task'

const SHARED_ROW_KEYS: Record<SharedRowKind, MessageKey> = {
  'ticket': 'common.sharedRow.ticket',
  'part': 'common.sharedRow.part',
  'station': 'common.sharedRow.station',
  'client PC': 'common.sharedRow.clientPc',
  'task': 'common.sharedRow.task'
}

/**
 * Why an organisation user may not change a shared row of `kind`: one sentence naming who may (shown by
 * `ReadOnlyNotice` and as the tooltip of the locked controls), in the current language.
 */
export function sharedRowReadOnlyReason(kind: SharedRowKind): string {
  return translate(currentAppLocale(), SHARED_ROW_KEYS[kind])
}

/**
 * The one rule for "may this viewer change this plant-data row" (tickets and their comments, attachments, escalation
 * and task links; inventory items; stations and their editors; client PCs): the backend's global-row rule
 * (`TenantWriteScope.EnsureMayChange`). A row without a real organisation (null, empty, missing, or a legacy
 * stand-in, see {@link realOrganizationId}) is shared and only holders of plant-wide access (`hasPlantWideAccess`:
 * platform administrators and the plant director, the backend's unscoped callers) change it; a missing field counts
 * as shared, so an incomplete row fails closed. Another organisation's rows never reach a tenant (the backend filters
 * them). Returns the reason to show, or null when the viewer may change the row. Role checks (who may edit a ticket
 * at all) stay with the page.
 */
export function rowChangeRefusal(row: OrganizationOwnedRow | null | undefined, plantWideAccess: boolean, kind: SharedRowKind): string | null {
  if (!row || plantWideAccess) return null
  return realOrganizationId(row.organizationId) === null ? sharedRowReadOnlyReason(kind) : null
}

/**
 * Stand-ins older backends return instead of a missing organisation: the client PC and machine lists answered
 * `"Heimdall Root"` for rows without one, and the development fallback principals carry `"Global"`. Neither is a real
 * organisation (the backend's MachineGroupController counts both as none), so both mean "no organisation", like null.
 */
export const NO_ORGANIZATION_PLACEHOLDERS: readonly string[] = ['Heimdall Root', 'Global']

/** A row's organisation id, or null when it has none (null, empty, or a legacy stand-in). */
export function realOrganizationId(id: unknown): string | null {
  if (typeof id !== 'string') return null
  const trimmed = id.trim()
  return trimmed && !NO_ORGANIZATION_PLACEHOLDERS.includes(trimmed) ? trimmed : null
}

/** A row without an organisation is a global row: every organisation sees it. */
export const NO_ORGANIZATION_LABEL = 'No organisation (visible to every organisation)'

/** The organisation's name when it is known, else its id; {@link NO_ORGANIZATION_LABEL} for none. */
export function organizationLabel(id: unknown, names: Readonly<Record<string, string>> = {}): string {
  const real = realOrganizationId(id)
  return real ? (names[real] || real) : NO_ORGANIZATION_LABEL
}
