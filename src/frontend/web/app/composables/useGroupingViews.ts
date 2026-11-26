import { apiV1 } from '~/utils/apiV1'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import type {
  DedicationMatrix, DedicationTargetType, PersonnelGroup, PersonnelGroupDetail
} from '~/types/groups'
import { useAuthSession } from '~/composables/useAuthSession'
import { roleSatisfies } from '~/utils/roles'
import { asFetchError } from '~/utils/fetchError'

/** A person who can be added to a team (`GET /api/v1/technician/candidates`). */
export interface TeamCandidate {
  id: string
  name: string
  email?: string
  role?: string
  isOutOfOffice?: boolean
}

export function errorText(caught: unknown, fallback: string): string {
  const err = asFetchError(caught)
  return err?.data?.message || err?.data?.error || err?.statusMessage || err?.message || fallback
}

/**
 * Data and actions of the grouping views (personnel groups, dedications board). Writes go through the
 * BFF to the delegation API, which enforces DelegationManagement and the tenant write scope; `canManage`
 * only decides whether the UI offers them.
 */
export function useGroupingViews() {
  const { userRole } = useAuthSession()
  const canManage = computed(() => roleSatisfies(userRole.value, 'DelegationManagement'))

  const groups = ref<PersonnelGroup[]>([])
  const matrix = ref<DedicationMatrix | null>(null)
  const candidates = ref<TeamCandidate[]>([])
  const loading = ref(false)
  const loadError = ref<string | null>(null)
  const busy = ref(false)

  async function loadGroups() {
    groups.value = await apiV1<PersonnelGroup[]>('Delegation/groups')
  }

  async function loadMatrix() {
    matrix.value = await apiV1<DedicationMatrix>('Delegation/dedications/matrix')
  }

  /** organizationId: only people of that organisation (an organisation's team accepts no one else). */
  async function loadCandidates(organizationId?: string | null) {
    const list = await apiV1<TeamCandidate[]>('Technician/candidates', { query: organizationId ? { organizationId } : undefined })
      .catch(() => [] as TeamCandidate[])
    candidates.value = Array.isArray(list) ? list : []
  }

  /** Groups and the board together; the board is optional for the group list (it only adds the dedications). */
  async function loadAll(options: { groups?: boolean; matrix?: boolean; candidates?: boolean } = { groups: true, matrix: true }) {
    loading.value = true
    try {
      const work: Promise<unknown>[] = []
      if (options.groups) work.push(loadGroups())
      if (options.matrix) work.push(options.groups ? loadMatrix().catch(() => { matrix.value = null }) : loadMatrix())
      if (options.candidates) work.push(loadCandidates())
      await Promise.all(work)
      loadError.value = null
    } catch (caught) {
      loadError.value = errorText(caught, 'Could not load the groups')
    } finally {
      loading.value = false
    }
  }

  async function run<T>(work: () => Promise<T>, success: string, failure: string): Promise<T | null> {
    busy.value = true
    try {
      const result = await work()
      if (success) toast.success(success)
      return result
    } catch (caught) {
      toast.error(errorText(caught, failure))
      return null
    } finally {
      busy.value = false
    }
  }

  const createGroup = (body: { name: string; description?: string; discipline: number; shiftPattern?: string; memberUserIds?: string[] }) =>
    run(() => apiV1<PersonnelGroup>('Delegation/groups', { method: 'POST', body }), 'Personnel group created', 'Could not create the group')

  const updateGroup = (id: string, body: { name: string; description?: string | null; discipline: number; shiftPattern?: string | null }) =>
    run(() => apiV1<PersonnelGroup>(`Delegation/groups/${encodeURIComponent(id)}`, { method: 'PUT', body }), 'Personnel group saved', 'Could not save the group')

  const deleteGroup = (id: string) =>
    run(() => apiV1(`Delegation/groups/${encodeURIComponent(id)}`, { method: 'DELETE' }).then(() => true), 'Personnel group deleted', 'Could not delete the group')

  const addMember = (groupId: string, userId: string, userName?: string) =>
    run(() => apiV1<PersonnelGroupDetail>(`Delegation/groups/${encodeURIComponent(groupId)}/members`, { method: 'POST', body: { userId, userName } }),
      'Member added', 'Could not add the member')

  const removeMember = (groupId: string, userId: string) =>
    run(() => apiV1<PersonnelGroupDetail>(`Delegation/groups/${encodeURIComponent(groupId)}/members/${encodeURIComponent(userId)}`, { method: 'DELETE' }),
      'Member removed', 'Could not remove the member')

  const dedicate = (machineGroupId: string, targetType: DedicationTargetType, targetId: string, targetName?: string) =>
    // true once added (callers only test it). Returning the untyped $fetch result instead made TypeScript compare Nitro's
    // response types of every route ("excessive stack depth").
    run(() => apiV1('Delegation/dedications/machine-group', { method: 'POST', body: { machineGroupId, targetType, targetId, targetName } }).then(() => true),
      'Dedication added', 'Could not add the dedication')

  const undedicate = (machineGroupId: string, targetType: DedicationTargetType, targetId: string) =>
    run(() => apiV1(`Delegation/dedications/machine-group/${encodeURIComponent(machineGroupId)}`, { method: 'DELETE', query: { targetType, targetId } }).then(() => true),
      'Dedication removed', 'Could not remove the dedication')

  return {
    canManage,
    groups,
    matrix,
    candidates,
    loading,
    loadError,
    busy,
    loadGroups,
    loadMatrix,
    loadCandidates,
    loadAll,
    createGroup,
    updateGroup,
    deleteGroup,
    addMember,
    removeMember,
    dedicate,
    undedicate
  }
}
