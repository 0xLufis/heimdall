<script setup lang="ts">
import { Chip } from '~/components/ui/chip'
import { computed, onMounted, ref } from 'vue'
import { Search, RefreshCw, ChevronsDownUp, ChevronsUpDown } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { NativeSelect, NativeSelectOption } from '~/components/ui/native-select'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import MachineGroupOverviewNode from '~/components/groups/MachineGroupOverviewNode.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { errorText } from '~/composables/useGroupingViews'
import { MACHINE_GROUP_TYPES } from '~/utils/machineGroupTree'
import { ancestorGroupIds } from '~/utils/groupRollup'
import type { GroupRollup } from '~/utils/groupRollup'
import type { DedicationCell, DedicationMatrix } from '~/types/groups'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * Machine groups as a live tree: every group with the stations of its subtree, their open / overdue /
 * critical tickets and health, and the teams and technicians dedicated to it (direct or inherited).
 */
const emit = defineEmits<{ (e: 'manage', id: string): void }>()

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

interface OverviewGroup { id: string; name: string; parentId?: string | null; groupType?: string | null; leadEngineerName?: string | null; description?: string | null }
interface Overview {
  groups: OverviewGroup[]
  rollups: Record<string, GroupRollup>
  machineCount: number
  openTicketCount: number
  overdueTicketCount: number
  ticketsAvailable: boolean
  dedications: DedicationMatrix | null
}

const data = ref<Overview | null>(null)
const loading = ref(false)
const error = ref<string | null>(null)
const { showSkeleton, track } = useInitialLoad(() => !!data.value)

const search = ref('')
const typeFilter = ref('all')
const onlyWithTickets = ref(false)
const onlyUndedicated = ref(false)
const expanded = ref(new Set<string>())

async function load() {
  loading.value = true
  try {
    const result = await $fetch<Overview>('/api/machine-groups/overview')
    const first = !data.value
    data.value = result
    error.value = null
    // Open the top two levels on the first load.
    if (first) expanded.value = new Set(result.groups.filter(g => !g.parentId || !result.groups.some(p => p.id === g.parentId)).map(g => g.id))
  } catch (caught) {
    error.value = errorText(caught, t('groups.overview.loadFailed'))
  } finally {
    loading.value = false
  }
}
onMounted(() => { track(load()) })

const groups = computed(() => data.value?.groups ?? [])
const ids = computed(() => new Set(groups.value.map(g => g.id)))
const byParent = computed(() => {
  const map = new Map<string, OverviewGroup[]>()
  for (const g of groups.value) {
    const key = g.parentId && ids.value.has(g.parentId) ? g.parentId : ''
    const list = map.get(key) ?? []
    list.push(g)
    map.set(key, list)
  }
  for (const list of map.values()) list.sort((a, b) => a.name.localeCompare(b.name))
  return map
})
const childrenOf = (id: string) => byParent.value.get(id) ?? []
const roots = computed(() => byParent.value.get('') ?? [])

const cellsByGroup = computed(() => {
  const map = new Map<string, DedicationCell[]>()
  for (const c of data.value?.dedications?.cells ?? []) {
    const list = map.get(c.machineGroupId) ?? []
    list.push(c)
    map.set(c.machineGroupId, list)
  }
  return map
})
const cellsOf = (id: string) => cellsByGroup.value.get(id) ?? []

const filtering = computed(() => !!search.value.trim() || typeFilter.value !== 'all' || onlyWithTickets.value || onlyUndedicated.value)

function matches(g: OverviewGroup): boolean {
  const q = search.value.trim().toLowerCase()
  if (q && !g.name.toLowerCase().includes(q) && !(g.description || '').toLowerCase().includes(q) &&
      !cellsOf(g.id).some(c => c.targetName.toLowerCase().includes(q))) return false
  if (typeFilter.value !== 'all' && g.groupType !== typeFilter.value) return false
  if (onlyWithTickets.value && !(data.value?.rollups[g.id]?.openTickets)) return false
  if (onlyUndedicated.value && cellsOf(g.id).some(c => c.targetType === 'group')) return false
  return true
}

/** Matches plus their ancestors (so a match keeps its place in the tree). */
const visibleIds = computed(() => {
  if (!filtering.value) return null
  const set = new Set<string>()
  for (const g of groups.value) {
    if (!matches(g)) continue
    set.add(g.id)
    for (const a of ancestorGroupIds(groups.value, g.id)) set.add(a)
  }
  return set
})
const visible = (id: string) => !visibleIds.value || visibleIds.value.has(id)
const effectiveExpanded = computed(() => visibleIds.value ?? expanded.value)

function toggle(id: string) {
  const next = new Set(expanded.value)
  if (next.has(id)) next.delete(id)
  else next.add(id)
  expanded.value = next
}
const expandAll = () => { expanded.value = new Set(groups.value.map(g => g.id)) }
const collapseAll = () => { expanded.value = new Set() }

const stats = computed(() => {
  const d = data.value
  if (!d) return []
  const overdue = d.overdueTicketCount
  const undedicated = d.dedications ? groups.value.filter(g => !cellsOf(g.id).length).length : null
  return [
    { key: 'groups', label: t('groups.overview.statGroups'), value: groups.value.length },
    { key: 'stations', label: t('groups.overview.statStations'), value: d.machineCount },
    { key: 'tickets', label: d.ticketsAvailable ? t('groups.overview.statOpenOverdue') : t('groups.overview.statOpen'), value: d.ticketsAvailable ? `${d.openTicketCount} (${overdue})` : t('groups.words.notAvailable') },
    { key: 'undedicated', label: t('groups.overview.statUndedicated'), value: undedicated ?? t('groups.words.notAvailable') }
  ]
})

defineExpose({ reload: load })
</script>

<template>
  <div class="space-y-4">
    <SkeletonStatTiles v-if="showSkeleton" />
    <div v-else class="grid grid-cols-2 lg:grid-cols-4 gap-3">
      <div v-for="s in stats" :key="s.key" class="rounded-lg border border-border bg-card p-3">
        <div class="text-xs text-muted-foreground">{{ s.label }}</div>
        <div class="text-xl font-bold tabular-nums">{{ s.value }}</div>
      </div>
    </div>

    <div class="flex flex-col md:flex-row gap-2 md:items-center">
      <div class="relative flex-1">
        <Search class="absolute left-3 top-1/2 -translate-y-1/2 size-4 text-muted-foreground" />
        <Input v-model="search" :placeholder="t('groups.overview.search')" class="pl-9" :aria-label="t('groups.overview.searchLabel')" />
      </div>
      <NativeSelect v-model="typeFilter" class="md:w-40" :aria-label="t('groups.overview.groupType')">
        <NativeSelectOption value="all">{{ t('groups.overview.allTypes') }}</NativeSelectOption>
        <NativeSelectOption v-for="gt in MACHINE_GROUP_TYPES" :key="gt" :value="gt">{{ tEnum('groups.type', gt) }}</NativeSelectOption>
      </NativeSelect>
      <Chip v-model="onlyWithTickets">{{ t('groups.overview.withOpenTickets') }}</Chip>
      <Chip v-model="onlyUndedicated">{{ t('groups.overview.noDedicatedTeam') }}</Chip>
      <div class="flex gap-1">
        <Button variant="ghost" size="icon" class="size-8" :aria-label="t('groups.overview.expandAll')" :title="t('groups.overview.expandAll')" @click="expandAll"><ChevronsUpDown class="size-4" /></Button>
        <Button variant="ghost" size="icon" class="size-8" :aria-label="t('groups.overview.collapseAll')" :title="t('groups.overview.collapseAll')" @click="collapseAll"><ChevronsDownUp class="size-4" /></Button>
        <Button variant="ghost" size="icon" class="size-8" :aria-label="t('groups.overview.refresh')" :title="t('groups.overview.refresh')" :disabled="loading" @click="load"><RefreshCw class="size-4" :class="loading ? 'animate-spin' : ''" /></Button>
      </div>
    </div>

    <div v-if="error" class="rounded-lg border border-destructive/40 bg-destructive/5 p-4 text-sm text-destructive">{{ error }}</div>
    <SkeletonCardGrid v-if="showSkeleton" :count="4" grid-class="grid-cols-1" card-class="h-28" />
    <div v-else-if="data && roots.length === 0" class="rounded-lg border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
      {{ t('groups.overview.empty') }}
    </div>
    <div v-else-if="data && visibleIds && visibleIds.size === 0" class="rounded-lg border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
      {{ t('groups.overview.noMatch') }}
    </div>
    <ul v-else-if="data" class="space-y-2" data-testid="overview-tree">
      <MachineGroupOverviewNode
        v-for="g in roots.filter(r => visible(r.id))"
        :key="g.id"
        :group="g"
        :depth="0"
        :children-of="childrenOf"
        :rollups="data.rollups"
        :cells-of="cellsOf"
        :expanded="effectiveExpanded"
        :visible="visible"
        @toggle="toggle"
        @manage="emit('manage', $event)"
      />
    </ul>
  </div>
</template>
