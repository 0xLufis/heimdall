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
