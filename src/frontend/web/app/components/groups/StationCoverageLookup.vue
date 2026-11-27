<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { computed, onMounted, ref, watch } from 'vue'
import { Search, UserCheck, UsersRound, Info } from 'lucide-vue-next'
import { Input } from '~/components/ui/input'
import { Badge } from '~/components/ui/badge'
import { NativeSelect, NativeSelectOption } from '~/components/ui/native-select'
import { DISCIPLINE_OPTIONS } from '~/utils/dedicationMatrix'
import { errorText } from '~/composables/useGroupingViews'
import type { MachineDedications } from '~/types/maintenance'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * "Who covers station X": asks the backend's own personnel resolution (the one tickets are routed
 * with) for a station and discipline, and lists the station's direct, inherited and technology
 * dedications next to it.
 */
const props = defineProps<{ initialMachineId?: string | null }>()

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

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

/** The resolution's dedication source in the current language; an unknown source shows as sent. */
const SOURCES = ['technology_dedication', 'complete_machine_dedication', 'machine_group', 'fallback', 'default'] as const
function sourceLabel(source?: string): string {
  const key = source || 'default'
  return (SOURCES as readonly string[]).includes(key) ? tEnum('groups.coverage.source', key) : key
}
const scheduleOptions = computed(() => [
  { value: 1, label: t('groups.coverage.shift') },
  { value: 2, label: t('groups.coverage.officeHours') },
  { value: 4, label: t('groups.coverage.onCall') }
])

async function lookup() {
  if (!machineId.value) { result.value = null; return }
  loading.value = true
  error.value = null
  try {
    // Who covers the station (the answer), and its dedications as context: a station without readable
    // dedications still shows its coverage.
    const id = encodeURIComponent(machineId.value)
    const [resolved, dedications] = await Promise.all([
      apiV1<Resolved>(`Delegation/resolve/${id}`, { query: { discipline: discipline.value || 99, scheduleType: scheduleType.value || 1 } }),
      apiV1<MachineDedications>(`Delegation/machine/${id}/dedications`).catch(() => null)
    ])
    result.value = { resolved, dedications }
  } catch (caught) {
    result.value = null
    error.value = errorText(caught, t('groups.coverage.resolveFailed'))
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
  <section class="rounded-lg border border-border bg-card p-4 space-y-3" aria-labelledby="coverage-heading" data-testid="coverage-lookup">
    <h2 id="coverage-heading" class="text-sm font-semibold flex items-center gap-2"><Search class="size-4" />{{ t('groups.coverage.heading') }}</h2>
    <div class="grid grid-cols-1 md:grid-cols-4 gap-2">
      <Input v-model="search" :placeholder="t('groups.coverage.filterStations')" :aria-label="t('groups.coverage.filterStations')" />
      <SearchableSelect
        v-model="machineId"
        :options="options.map(s => ({ id: s.id, label: label(s) }))"
        :placeholder="t('groups.coverage.chooseStation')"
        clearable
        empty-value=""
        class="md:col-span-1"
        :aria-label="t('groups.coverage.station')"
        data-testid="coverage-station"
      />
      <NativeSelect v-model="discipline" block :aria-label="t('groups.coverage.discipline')">
        <NativeSelectOption v-for="d in DISCIPLINE_OPTIONS" :key="d.value" :value="d.value">{{ tEnum('groups.discipline', d.label) }}</NativeSelectOption>
      </NativeSelect>
      <SegmentedControl
        v-model="scheduleType"
        :options="scheduleOptions"
        size="lg"
        block
        :aria-label="t('groups.coverage.schedule')"
      />
    </div>

    <p v-if="loading" class="text-xs text-muted-foreground">{{ t('groups.coverage.resolving') }}</p>
    <p v-else-if="error" class="text-sm text-destructive">{{ error }}</p>
    <div v-else-if="result" class="grid grid-cols-1 lg:grid-cols-2 gap-3" data-testid="coverage-result">
      <div class="rounded-lg border border-border bg-muted p-3 space-y-1.5">
        <div class="text-xs font-semibold text-foreground">{{ t('groups.coverage.resolvedResponsible') }}</div>
        <div class="flex items-center gap-2 text-sm">
          <UserCheck class="size-4" />
          <span class="font-semibold">{{ result.resolved.effectiveAssigneeName || t('groups.coverage.noIndividual') }}</span>
        </div>
        <div v-if="result.resolved.effectiveGroupName" class="flex items-center gap-2 text-sm">
          <UsersRound class="size-4" />
          <NuxtLink v-if="result.resolved.effectiveGroupId" :to="`/dashboard/personnel-groups/${result.resolved.effectiveGroupId}`" class="hover:underline">{{ result.resolved.effectiveGroupName }}</NuxtLink>
          <span v-else>{{ result.resolved.effectiveGroupName }}</span>
        </div>
        <div class="flex flex-wrap gap-1">
          <Badge variant="outline" class="text-2xs">{{ sourceLabel(result.resolved.dedicationSource) }}</Badge>
          <Badge v-if="result.resolved.recipeName" variant="secondary" class="text-2xs">{{ result.resolved.recipeName }}</Badge>
          <Badge v-if="result.resolved.isOnCallFallback" variant="secondary" class="text-2xs">{{ t('groups.coverage.onCallFallback') }}</Badge>
        </div>
        <p class="text-xs text-muted-foreground flex gap-1.5"><Info class="size-3.5 shrink-0 mt-0.5" />{{ result.resolved.resolutionReason }}</p>
      </div>
      <div v-if="result.dedications" class="rounded-lg border border-border p-3 space-y-2 text-sm">
        <div class="text-xs font-medium text-muted-foreground">{{ t('groups.coverage.stationDedications') }}</div>
        <div>
          <span class="text-xs text-muted-foreground">{{ t('groups.coverage.directLabel') }}</span>
          <span v-if="!(result.dedications.directDedications ?? []).length" class="text-xs italic text-muted-foreground"> {{ t('groups.words.none') }}</span>
          <Badge v-for="d in result.dedications.directDedications ?? []" :key="`${d.targetId}-${d.technology}`" variant="default" class="ml-1 text-2xs">{{ d.targetName }} · {{ d.technology }}</Badge>
        </div>
        <div>
          <span class="text-xs text-muted-foreground">{{ t('groups.coverage.inheritedLabel') }}</span>
          <span v-if="!result.dedications.inheritedDedications.length" class="text-xs italic text-muted-foreground"> {{ t('groups.words.none') }}</span>
          <Badge v-for="d in result.dedications.inheritedDedications" :key="d.machineGroupId" variant="outline" class="ml-1 text-2xs">
            {{ t('groups.coverage.via', { name: d.dedicatedPerson?.userName || d.dedicatedGroup?.groupName, group: d.machineGroupName }) }}
          </Badge>
        </div>
        <div>
          <span class="text-xs text-muted-foreground">{{ t('groups.coverage.technologyTeams') }}</span>
          <span v-if="!result.dedications.technologicalGroupDedications.length" class="text-xs italic text-muted-foreground"> {{ t('groups.words.none') }}</span>
          <Badge v-for="tg in result.dedications.technologicalGroupDedications" :key="`${tg.groupId}-${tg.technology}`" variant="secondary" class="ml-1 text-2xs" :class="tg.isSuperseded ? 'line-through opacity-60' : ''">
            {{ tg.groupName }} ({{ tg.technology }})
          </Badge>
        </div>
      </div>
    </div>
    <p v-else class="text-xs text-muted-foreground">{{ t('groups.coverage.hint') }}</p>
  </section>
</template>
