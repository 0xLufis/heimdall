import type { H3Event } from 'h3'
import { sessionOrganizationId } from './backendProxy'

/**
 * Per-organisation instances of the BFF's in-process stores (parts inventory, skills, ticket
 * templates). Nitro keeps these in module memory; without a partition every tenant read and wrote
 * the same instance. Each organisation gets its own instance, created on first use; callers without
 * an active organisation share {@link NO_ORGANIZATION_KEY}.
 *
 * The key comes from the session only ({@link organizationKeyFor}), never from the request.
 */

/** Partition of callers without an active organisation (and of process-internal callers, tests). */
export const NO_ORGANIZATION_KEY = ''

/** The caller's partition key: the session's active organisation, or {@link NO_ORGANIZATION_KEY}. */
export async function organizationKeyFor(event: H3Event): Promise<string> {
  return (await sessionOrganizationId(event)) ?? NO_ORGANIZATION_KEY
}

export interface OrganizationPartitions<T> {
  /** The organisation's instance (created on first use). */
  (organizationKey: string): T
  /** Drops every organisation's instance except the shared no-organisation one (tests). */
  reset(): void
}

/**
 * One `T` per organisation. `shared` is the {@link NO_ORGANIZATION_KEY} instance, so a store's
 * existing module-level export stays the no-organisation partition.
 */
export function organizationPartitions<T>(create: () => T, shared: T = create()): OrganizationPartitions<T> {
  const instances = new Map<string, T>([[NO_ORGANIZATION_KEY, shared]])
  const forOrganization = ((organizationKey: string): T => {
    let instance = instances.get(organizationKey)
    if (instance === undefined) {
      instance = create()
      instances.set(organizationKey, instance)
    }
    return instance
  }) as OrganizationPartitions<T>
  forOrganization.reset = () => {
    for (const key of [...instances.keys()]) if (key !== NO_ORGANIZATION_KEY) instances.delete(key)
  }
  return forOrganization
}
