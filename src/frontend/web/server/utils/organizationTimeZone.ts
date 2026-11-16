import type { H3Event } from 'h3'
import { createError } from 'h3'
import { backendFetch } from './backendFetch'
import { DEFAULT_TIME_ZONE, normalizeTimeZone } from '../../shared/timeZones'

/** `GET/PUT /api/v1/organization/{id}/settings` and `GET /api/v1/organization/time-zone`. */
export interface OrganizationSettings {
  organizationId: string | null
  /** IANA time zone id; `UTC` by default. */
  timeZone: string
  /** True while the organisation has not chosen a zone. */
  isDefault: boolean
  /** The zone's offset from UTC right now, minutes. */
  utcOffsetMinutes: number
  updatedAt?: string | null
  updatedBy?: string | null
}

/**
 * The time zone that applies to the caller: the active organisation's, `UTC` without one. A backend
 * that cannot answer also gives `UTC`: day buckets then are UTC days and say so.
 */
export async function activeTimeZone(event: H3Event): Promise<string> {
  try {
    const settings = await backendFetch<OrganizationSettings>(event, 'Organization/time-zone')
    return normalizeTimeZone(settings?.timeZone) ?? DEFAULT_TIME_ZONE
  } catch {
    return DEFAULT_TIME_ZONE
  }
}

/** Time zone per organisation the caller can see (backend directory); empty when the backend cannot answer. */
export async function organizationTimeZones(event: H3Event): Promise<Map<string, string>> {
  try {
    const directory = await backendFetch<{ organizations?: Array<{ id: string; timeZone?: string }> }>(event, 'Organization')
    return new Map((directory?.organizations ?? []).map(o => [o.id, normalizeTimeZone(o.timeZone) ?? DEFAULT_TIME_ZONE]))
  } catch {
    return new Map()
  }
}

export function organizationSettings(event: H3Event, organizationId: string): Promise<OrganizationSettings> {
  return backendFetch<OrganizationSettings>(event, `Organization/${encodeURIComponent(organizationId)}/settings`)
}

/** 400 for an unknown zone; the backend validates again and checks the caller's right to change the organisation. */
export function saveOrganizationTimeZone(event: H3Event, organizationId: string, timeZone: unknown): Promise<OrganizationSettings> {
  const normalized = normalizeTimeZone(timeZone)
  if (!normalized) {
    throw createError({ statusCode: 400, statusMessage: `Unknown time zone '${String(timeZone)}'. Use an IANA name such as 'Europe/Berlin' or 'UTC'.` })
  }
  return backendFetch<OrganizationSettings>(event, `Organization/${encodeURIComponent(organizationId)}/settings`, { method: 'PUT', body: { timeZone: normalized } })
}
