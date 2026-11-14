<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { Search, UserCheck, UsersRound, Info } from 'lucide-vue-next'
import { Input } from '~/components/ui/input'
import { Badge } from '~/components/ui/badge'
import { NativeSelect, NativeSelectOption } from '~/components/ui/native-select'
import { DISCIPLINE_OPTIONS } from '~/utils/dedicationMatrix'
import { errorText } from '~/composables/useGroupingViews'
import type { MachineDedications } from '~/types/maintenance'

/**
 * "Who covers station X": asks the backend's own personnel resolution (the one tickets are routed
 * with) for a station and discipline, and lists the station's direct, inherited and technology
 * dedications next to it.
 */
const props = defineProps<{ initialMachineId?: string | null }>()

interface StationOption { id: string; name?: string; customIdentifier?: string; machineType?: string | null }
interface Resolved {
  recipeName?: string
  effectiveAssigneeId?: string | null
  effectiveAssigneeName?: string | null
  effectiveGroupId?: string | null
  effectiveGroupName?: string | null
  isOnCallFallback?: boolean
  resolutionReason?: string
  dedicationSource?: string
  technology?: string | null
}

const stations = ref<StationOption[]>([])
const search = ref('')
const machineId = ref(props.initialMachineId || '')
const discipline = ref(99)
const scheduleType = ref(1)
const loading = ref(false)
const error = ref<string | null>(null)
const result = ref<{ resolved: Resolved; dedications: MachineDedications | null } | null>(null)

const label = (s: StationOption) => s.customIdentifier && s.name && s.customIdentifier !== s.name ? `${s.customIdentifier} - ${s.name}` : (s.customIdentifier || s.name || s.id)
const options = computed(() => {
  const q = search.value.trim().toLowerCase()
  return stations.value
    .filter(s => !q || label(s).toLowerCase().includes(q) || (s.machineType || '').toLowerCase().includes(q))
    .sort((a, b) => label(a).localeCompare(label(b)))
    .slice(0, 300)
})

const SOURCE_LABEL: Record<string, string> = {
  technology_dedication: 'Technology dedication',
  complete_machine_dedication: 'Complete machine dedication',
  machine_group: 'Machine group (recipe or lead)',
  fallback: 'Fallback',
  default: 'Default'
}

async function lookup() {
  if (!machineId.value) { result.value = null; return }
  loading.value = true
  error.value = null
  try {
    result.value = await $fetch<{ resolved: Resolved; dedications: MachineDedications | null }>(
      `/api/dedications/coverage/${encodeURIComponent(machineId.value)}`,
      { query: { discipline: discipline.value, scheduleType: scheduleType.value } })
  } catch (caught) {
    result.value = null
    error.value = errorText(caught, 'Could not resolve who covers this station')
  } finally {
    loading.value = false
  }
}

onMounted(async () => {
  const list = await $fetch<StationOption[]>('/api/machines').catch(() => [] as StationOption[])
  stations.value = Array.isArray(list) ? list : []
  if (machineId.value) lookup()
})
watch([machineId, discipline, scheduleType], lookup)
</script>

<template>
  <section class="rounded-xl border border-border bg-card p-4 space-y-3" aria-labelledby="coverage-heading" data-testid="coverage-lookup">
    <h2 id="coverage-heading" class="text-sm font-semibold flex items-center gap-2"><Search class="size-4" />Who covers a station?</h2>
    <div class="grid grid-cols-1 md:grid-cols-4 gap-2">
      <Input v-model="search" placeholder="Filter stations" aria-label="Filter stations" />
      <NativeSelect v-model="machineId" class="w-full md:col-span-1" aria-label="Station" data-testid="coverage-station">
        <NativeSelectOption value="">Choose a station…</NativeSelectOption>
        <NativeSelectOption v-for="s in options" :key="s.id" :value="s.id">{{ label(s) }}</NativeSelectOption>
      </NativeSelect>
      <NativeSelect v-model="discipline" class="w-full" aria-label="Discipline">
        <NativeSelectOption v-for="d in DISCIPLINE_OPTIONS" :key="d.value" :value="d.value">{{ d.label }}</NativeSelectOption>
      </NativeSelect>
      <NativeSelect v-model="scheduleType" class="w-full" aria-label="Schedule">
        <NativeSelectOption :value="1">During a shift</NativeSelectOption>
        <NativeSelectOption :value="2">Office hours</NativeSelectOption>
        <NativeSelectOption :value="4">On call (off hours)</NativeSelectOption>
      </NativeSelect>
    </div>

    <p v-if="loading" class="text-xs text-muted-foreground">Resolving…</p>
    <p v-else-if="error" class="text-sm text-destructive">{{ error }}</p>
    <div v-else-if="result" class="grid grid-cols-1 lg:grid-cols-2 gap-3" data-testid="coverage-result">
      <div class="rounded-lg border border-violet-500/30 bg-violet-500/5 p-3 space-y-1.5">
        <div class="text-xs font-semibold uppercase tracking-wide text-violet-700 dark:text-violet-300">Resolved responsible</div>
        <div class="flex items-center gap-2 text-sm">
          <UserCheck class="size-4" />
          <span class="font-semibold">{{ result.resolved.effectiveAssigneeName || 'No individual' }}</span>
        </div>
        <div v-if="result.resolved.effectiveGroupName" class="flex items-center gap-2 text-sm">
          <UsersRound class="size-4" />
          <NuxtLink v-if="result.resolved.effectiveGroupId" :to="`/dashboard/personnel-groups/${result.resolved.effectiveGroupId}`" class="hover:underline">{{ result.resolved.effectiveGroupName }}</NuxtLink>
          <span v-else>{{ result.resolved.effectiveGroupName }}</span>
        </div>
        <div class="flex flex-wrap gap-1">
          <Badge variant="outline" class="text-[10px]">{{ SOURCE_LABEL[result.resolved.dedicationSource || 'default'] ?? result.resolved.dedicationSource }}</Badge>
          <Badge v-if="result.resolved.recipeName" variant="secondary" class="text-[10px]">{{ result.resolved.recipeName }}</Badge>
          <Badge v-if="result.resolved.isOnCallFallback" variant="secondary" class="text-[10px]">On-call fallback</Badge>
        </div>
        <p class="text-xs text-muted-foreground flex gap-1.5"><Info class="size-3.5 shrink-0 mt-0.5" />{{ result.resolved.resolutionReason }}</p>
      </div>
      <div v-if="result.dedications" class="rounded-lg border border-border p-3 space-y-2 text-sm">
        <div class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Station dedications</div>
        <div>
          <span class="text-xs text-muted-foreground">Direct:</span>
          <span v-if="!(result.dedications.directDedications ?? []).length" class="text-xs italic text-muted-foreground"> none</span>
          <Badge v-for="d in result.dedications.directDedications ?? []" :key="`${d.targetId}-${d.technology}`" variant="default" class="ml-1 text-[10px]">{{ d.targetName }} · {{ d.technology }}</Badge>
        </div>
        <div>
          <span class="text-xs text-muted-foreground">Inherited:</span>
          <span v-if="!result.dedications.inheritedDedications.length" class="text-xs italic text-muted-foreground"> none</span>
          <Badge v-for="d in result.dedications.inheritedDedications" :key="d.machineGroupId" variant="outline" class="ml-1 text-[10px]">
            {{ d.dedicatedPerson?.userName || d.dedicatedGroup?.groupName }} via {{ d.machineGroupName }}
          </Badge>
        </div>
        <div>
          <span class="text-xs text-muted-foreground">Technology teams:</span>
          <span v-if="!result.dedications.technologicalGroupDedications.length" class="text-xs italic text-muted-foreground"> none</span>
          <Badge v-for="t in result.dedications.technologicalGroupDedications" :key="`${t.groupId}-${t.technology}`" variant="secondary" class="ml-1 text-[10px]" :class="t.isSuperseded ? 'line-through opacity-60' : ''">
            {{ t.groupName }} ({{ t.technology }})
          </Badge>
        </div>
      </div>
    </div>
    <p v-else class="text-xs text-muted-foreground">Pick a station to see who a new ticket on it would be routed to.</p>
  </section>
</template>
