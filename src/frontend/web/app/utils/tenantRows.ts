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
