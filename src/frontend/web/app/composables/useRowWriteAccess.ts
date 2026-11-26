import { computed } from 'vue'
import { useAuthSession } from './useAuthSession'
import { hasPlantWideAccess } from '~/utils/roles'
import { rowChangeRefusal, type OrganizationOwnedRow, type SharedRowKind } from '~/utils/tenantRows'

/**
 * The signed-in viewer's side of {@link rowChangeRefusal}: `refusal(row, kind)` is the reason the viewer may not
 * change a shared (organisation-less) row, or null. Pages use it to show `ReadOnlyNotice` and lock their controls
 * with the same sentence; the backend's 403 stays the authority.
 */
export function useRowWriteAccess() {
  const { userRole } = useAuthSession()
  const plantWide = computed(() => hasPlantWideAccess(userRole.value))
  const refusal = (row: OrganizationOwnedRow | null | undefined, kind: SharedRowKind): string | null =>
    rowChangeRefusal(row, plantWide.value, kind)
  return { plantWide, refusal }
}
