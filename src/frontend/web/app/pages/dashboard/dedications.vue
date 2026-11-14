<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute } from 'vue-router'
import { Grid3x3, RefreshCw, Search, UsersRound, User } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { NativeSelect, NativeSelectOption } from '~/components/ui/native-select'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import GroupingViewNav from '~/components/groups/GroupingViewNav.vue'
import DedicationMatrixBoard from '~/components/groups/DedicationMatrixBoard.vue'
import StationCoverageLookup from '~/components/groups/StationCoverageLookup.vue'
import { useGroupingViews } from '~/composables/useGroupingViews'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { DISCIPLINE_OPTIONS } from '~/utils/dedicationMatrix'
import type { DedicationTargetType } from '~/types/groups'

definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const views = useGroupingViews()
const { matrix, canManage } = views
const { showSkeleton, track } = useInitialLoad(() => !!matrix.value)

const mode = ref<'groups' | 'technicians'>(route.query.mode === 'technicians' ? 'technicians' : 'groups')
const rowFilter = ref('')
const columnFilter = ref('')
const disciplineFilter = ref('all')
const uncoveredOnly = ref(false)
const highlightTeamId = computed(() => typeof route.query.team === 'string' ? route.query.team : null)
const stationId = computed(() => typeof route.query.station === 'string' ? route.query.station : null)

const load = () => views.loadAll({ matrix: true })
onMounted(() => { track(load()) })

const summary = computed(() => {
  const m = matrix.value
  if (!m) return null
  const covered = new Set(m.cells.map(c => c.machineGroupId))
  return {
    groups: m.machineGroups.length,
    uncovered: m.machineGroups.filter(g => !covered.has(g.id)).length,
    direct: m.cells.filter(c => c.isDirect).length,
    inherited: m.cells.filter(c => !c.isDirect).length
  }
})

async function onDedicate(machineGroupId: string, targetType: DedicationTargetType, targetId: string, targetName: string) {
  if (await views.dedicate(machineGroupId, targetType, targetId, targetName)) await views.loadMatrix()
}

const pendingRemoval = ref<{ machineGroupId: string; targetType: DedicationTargetType; targetId: string; targetName: string } | null>(null)
const pendingGroupName = computed(() => matrix.value?.machineGroups.find(g => g.id === pendingRemoval.value?.machineGroupId)?.name ?? '')
function onRemove(machineGroupId: string, targetType: DedicationTargetType, targetId: string, targetName: string) {
  pendingRemoval.value = { machineGroupId, targetType, targetId, targetName }
}
async function confirmRemoval() {
  const p = pendingRemoval.value
  if (!p) return
  const ok = await views.undedicate(p.machineGroupId, p.targetType, p.targetId)
  pendingRemoval.value = null
  if (ok) await views.loadMatrix()
}
</script>

<template>
  <div class="space-y-6 pb-12">
    <div class="flex flex-col lg:flex-row lg:items-end justify-between gap-4 border-b border-border pb-5">
      <div>
        <div class="flex items-center gap-2 text-xs font-bold uppercase tracking-wider text-violet-600 dark:text-violet-400 mb-1">
          <NuxtLink to="/dashboard" class="hover:underline">Dashboard</NuxtLink>
          <span class="text-muted-foreground/60">/</span>
          <span class="text-muted-foreground">Dedications</span>
        </div>
        <h1 class="text-2xl font-black tracking-tight text-foreground flex items-center gap-3">
          <div class="p-2 rounded-xl bg-violet-500/10 text-violet-600 dark:text-violet-400 border border-violet-500/20">
            <Grid3x3 class="h-6 w-6" />
          </div>
          <span>Dedications Board</span>
        </h1>
        <p class="text-sm text-muted-foreground mt-1 max-w-3xl">
          Who is dedicated to which machine group. A dedication on a group applies to every group below it;
          solid cells are set on the row itself, dashed ones are inherited. Dedications are delegation recipes,
          so tickets are routed the same way.
        </p>
        <GroupingViewNav current="dedications" class="mt-3" />
      </div>
      <div class="flex items-center gap-2">
        <div class="inline-flex rounded-lg border border-border p-0.5" role="group" aria-label="Columns">
          <Button size="sm" :variant="mode === 'groups' ? 'default' : 'ghost'" class="h-7 text-xs" :aria-pressed="mode === 'groups'" @click="mode = 'groups'">
            <UsersRound class="size-3.5 mr-1" />Teams
          </Button>
          <Button size="sm" :variant="mode === 'technicians' ? 'default' : 'ghost'" class="h-7 text-xs" :aria-pressed="mode === 'technicians'" data-testid="mode-technicians" @click="mode = 'technicians'">
            <User class="size-3.5 mr-1" />Technicians
          </Button>
        </div>
        <Button variant="outline" size="sm" class="rounded-xl text-xs" :disabled="views.loading.value" @click="load">
          <RefreshCw class="w-3.5 h-3.5 mr-1.5" :class="views.loading.value ? 'animate-spin' : ''" />Refresh
        </Button>
      </div>
    </div>

    <div v-if="summary" class="grid grid-cols-2 lg:grid-cols-4 gap-3">
      <div class="rounded-xl border border-border bg-card p-3"><div class="text-xs text-muted-foreground">Machine groups</div><div class="text-xl font-bold tabular-nums">{{ summary.groups }}</div></div>
      <div class="rounded-xl border border-border bg-card p-3"><div class="text-xs text-muted-foreground">Without any dedication</div><div class="text-xl font-bold tabular-nums" :class="summary.uncovered ? 'text-amber-600 dark:text-amber-400' : ''">{{ summary.uncovered }}</div></div>
      <div class="rounded-xl border border-border bg-card p-3"><div class="text-xs text-muted-foreground">Direct dedications</div><div class="text-xl font-bold tabular-nums">{{ summary.direct }}</div></div>
      <div class="rounded-xl border border-border bg-card p-3"><div class="text-xs text-muted-foreground">Inherited cells</div><div class="text-xl font-bold tabular-nums">{{ summary.inherited }}</div></div>
    </div>

    <div class="flex flex-col md:flex-row gap-2">
      <div class="relative flex-1">
        <Search class="absolute left-3 top-1/2 -translate-y-1/2 size-4 text-muted-foreground" />
        <Input v-model="rowFilter" placeholder="Filter machine groups" class="pl-9" aria-label="Filter machine groups" />
      </div>
      <Input v-model="columnFilter" :placeholder="mode === 'groups' ? 'Filter teams' : 'Filter technicians'" class="md:w-56" :aria-label="mode === 'groups' ? 'Filter teams' : 'Filter technicians'" />
      <NativeSelect v-if="mode === 'groups'" v-model="disciplineFilter" class="md:w-44" aria-label="Discipline">
        <NativeSelectOption value="all">All disciplines</NativeSelectOption>
        <NativeSelectOption v-for="d in DISCIPLINE_OPTIONS" :key="d.value" :value="String(d.value)">{{ d.label }}</NativeSelectOption>
      </NativeSelect>
      <label class="inline-flex items-center gap-2 text-xs text-muted-foreground px-2">
        <input v-model="uncoveredOnly" type="checkbox" class="accent-violet-600" />
        Only uncovered groups
      </label>
    </div>

    <div v-if="views.loadError.value" class="rounded-xl border border-destructive/40 bg-destructive/5 p-4 text-sm text-destructive">{{ views.loadError.value }}</div>

    <SkeletonTable v-if="showSkeleton" :columns="6" :toolbar="false" />
    <template v-else-if="matrix">
      <div v-if="matrix.machineGroups.length === 0" class="rounded-xl border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
        No machine groups yet. <NuxtLink to="/dashboard/machine-groups" class="underline">Create the hierarchy</NuxtLink> first.
      </div>
      <div v-else-if="mode === 'groups' && matrix.personnelGroups.length === 0" class="rounded-xl border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
        No personnel groups yet. <NuxtLink to="/dashboard/personnel-groups" class="underline">Create a team</NuxtLink> to dedicate it.
      </div>
      <DedicationMatrixBoard
        v-else
        :matrix="matrix"
        :mode="mode"
        :can-manage="canManage"
        :row-filter="rowFilter"
        :column-filter="columnFilter"
        :discipline-filter="disciplineFilter"
        :uncovered-only="uncoveredOnly"
        :highlight-team-id="highlightTeamId"
        @dedicate="onDedicate"
        @remove="onRemove"
      />
      <div class="flex flex-wrap items-center gap-4 text-xs text-muted-foreground">
        <span class="inline-flex items-center gap-1.5"><span class="inline-block w-5 h-3 rounded bg-violet-600" />Direct</span>
        <span class="inline-flex items-center gap-1.5"><span class="inline-block w-5 h-3 rounded border border-dashed border-violet-500/60" />Inherited from a parent group</span>
        <span v-if="mode === 'technicians'" class="inline-flex items-center gap-1.5"><span class="inline-block w-5 h-3 rounded bg-violet-500/20" />Through a team</span>
        <span v-if="canManage">Click an empty or inherited cell to dedicate, a direct one to remove it; right-click for more.</span>
        <span v-else>Read only: changing dedications needs the delegation management permission.</span>
      </div>
    </template>

    <StationCoverageLookup :initial-machine-id="stationId" />

    <ConfirmActionDialog
      :open="!!pendingRemoval"
      :title="`Remove ${pendingRemoval?.targetName ?? ''} from ${pendingGroupName}?`"
      description="The dedication recipe for this pair is removed (a recipe shared with other groups or teams only loses this one). Groups below stop inheriting it."
      confirm-label="Remove"
      :busy="views.busy.value"
      @update:open="v => { if (!v) pendingRemoval = null }"
      @confirm="confirmRemoval"
    />
  </div>
</template>
