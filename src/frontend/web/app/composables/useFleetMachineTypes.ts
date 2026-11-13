import { computed, ref, type ComputedRef, type Ref } from 'vue'
import type { MachineGroup } from '~/types/maintenance'
import { machineTypeOptions } from '~/utils/machineGroupTree'

/**
 * The machine types (technologies) of the caller's fleet: every `machineType` on the machines the
 * caller can see (`GET /api/machines`, tenant-scoped by the backend) plus the types machine groups
 * already reference, sorted and de-duplicated (`machineTypeOptions`). Replaces the hard-coded type
 * lists the delegation dialogs used to carry; `extra` keeps types an existing rule or group refers
 * to selectable even after the last machine of that type is gone.
 */
export function useFleetMachineTypes(extra: () => readonly string[] = () => []): {
  machineTypes: ComputedRef<string[]>
  isLoading: Ref<boolean>
  load: () => Promise<void>
} {
  const machines = ref<Array<{ machineType?: string | null }>>([])
  const groups = ref<MachineGroup[]>([])
  const isLoading = ref(false)

  async function load(): Promise<void> {
    isLoading.value = true
    try {
      const [machineList, groupList] = await Promise.all([
        $fetch<unknown>('/api/machines').catch(() => []),
        $fetch<unknown>('/api/machine-groups').catch(() => [])
      ])
      machines.value = Array.isArray(machineList) ? machineList : []
      groups.value = Array.isArray(groupList) ? groupList : []
    } finally {
      isLoading.value = false
    }
  }

  const machineTypes = computed(() => machineTypeOptions(
    [...machines.value, ...extra().map(machineType => ({ machineType }))],
    groups.value
  ))

  return { machineTypes, isLoading, load }
}
