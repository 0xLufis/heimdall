import { organizationLabel } from '~/utils/tenantRows'

/**
 * Names of the organisations the caller may see (`GET /api/organizations`: every organisation for plant-wide
 * access, otherwise the caller's own), loaded once in the browser and shared. `organizationLabel` falls back to the
 * id for an organisation that is not listed and says "No organisation (visible to every organisation)" for none.
 */
export function useOrganizationNames() {
  const names = useState<Record<string, string>>('organization_names', () => ({}))
  const requested = useState<boolean>('organization_names_requested', () => false)

  if (typeof window !== 'undefined' && !requested.value) {
    requested.value = true
    void (async () => {
      try {
        const res = await $fetch<{ organizations?: Array<{ id?: unknown; name?: unknown }> }>('/api/organizations')
        const listed = Array.isArray(res?.organizations) ? res.organizations : []
        names.value = Object.fromEntries(listed
          .filter(o => typeof o?.id === 'string' && o.id)
          .map(o => [o.id as string, typeof o.name === 'string' && o.name.trim() ? o.name.trim() : o.id as string]))
      } catch {
        // Ids stay unnamed (shown as ids); the next consumer asks again.
        requested.value = false
      }
    })()
  }

  return {
    names,
    organizationLabel: (id: unknown) => organizationLabel(id, names.value)
  }
}
