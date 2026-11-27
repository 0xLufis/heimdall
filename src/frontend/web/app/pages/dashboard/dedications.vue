<script setup lang="ts">
import { Chip } from '~/components/ui/chip'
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
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()
const disciplineOptions = computed(() => DISCIPLINE_OPTIONS.map(d => ({ value: d.value, label: tEnum('people.discipline', d.label) })))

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
        <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
          <Grid3x3 class="h-6 w-6 shrink-0 text-muted-foreground" />
          <span>{{ t('people.dedications.title') }}</span>
        </h1>
        <p class="text-sm text-muted-foreground mt-1 max-w-3xl">
          {{ t('people.dedications.intro') }}
        </p>
        <GroupingViewNav current="dedications" class="mt-3" />
      </div>
      <div class="flex items-center gap-2">
        <div class="inline-flex rounded-lg border border-border p-0.5" role="group" :aria-label="t('people.dedications.columns')">
          <Button size="sm" :variant="mode === 'groups' ? 'default' : 'ghost'" class="h-7 text-xs" :aria-pressed="mode === 'groups'" @click="mode = 'groups'">
            <UsersRound class="size-3.5 mr-1" />{{ t('people.dedications.teams') }}
          </Button>
          <Button size="sm" :variant="mode === 'technicians' ? 'default' : 'ghost'" class="h-7 text-xs" :aria-pressed="mode === 'technicians'" data-testid="mode-technicians" @click="mode = 'technicians'">
            <User class="size-3.5 mr-1" />{{ t('people.dedications.technicians') }}
          </Button>
        </div>
        <Button variant="outline" size="sm" class="rounded-lg text-xs" :disabled="views.loading.value" @click="load">
          <RefreshCw class="w-3.5 h-3.5 mr-1.5" :class="views.loading.value ? 'animate-spin' : ''" />{{ t('people.dedications.refresh') }}
        </Button>
      </div>
    </div>

    <div v-if="summary" class="grid grid-cols-2 lg:grid-cols-4 gap-3">
      <div class="rounded-lg border border-border bg-card p-3"><div class="text-xs text-muted-foreground">{{ t('people.dedications.machineGroups') }}</div><div class="text-xl font-bold tabular-nums">{{ summary.groups }}</div></div>
      <div class="rounded-lg border border-border bg-card p-3"><div class="text-xs text-muted-foreground">{{ t('people.dedications.uncovered') }}</div><div class="text-xl font-bold tabular-nums" :class="summary.uncovered ? 'text-amber-600 dark:text-amber-400' : ''">{{ summary.uncovered }}</div></div>
      <div class="rounded-lg border border-border bg-card p-3"><div class="text-xs text-muted-foreground">{{ t('people.dedications.direct') }}</div><div class="text-xl font-bold tabular-nums">{{ summary.direct }}</div></div>
      <div class="rounded-lg border border-border bg-card p-3"><div class="text-xs text-muted-foreground">{{ t('people.dedications.inherited') }}</div><div class="text-xl font-bold tabular-nums">{{ summary.inherited }}</div></div>
    </div>

    <div class="flex flex-col md:flex-row gap-2">
      <div class="relative flex-1">
        <Search class="absolute left-3 top-1/2 -translate-y-1/2 size-4 text-muted-foreground" />
        <Input v-model="rowFilter" :placeholder="t('people.dedications.filterRows')" class="pl-9" :aria-label="t('people.dedications.filterRows')" />
      </div>
      <Input v-model="columnFilter" :placeholder="t(mode === 'groups' ? 'people.dedications.filterTeams' : 'people.dedications.filterTechnicians')" class="md:w-56" :aria-label="t(mode === 'groups' ? 'people.dedications.filterTeams' : 'people.dedications.filterTechnicians')" />
      <NativeSelect v-if="mode === 'groups'" v-model="disciplineFilter" class="md:w-44" :aria-label="t('people.dedications.discipline')">
        <NativeSelectOption value="all">{{ t('people.dedications.allDisciplines') }}</NativeSelectOption>
        <NativeSelectOption v-for="d in disciplineOptions" :key="d.value" :value="String(d.value)">{{ d.label }}</NativeSelectOption>
      </NativeSelect>
      <Chip v-model="uncoveredOnly">{{ t('people.dedications.uncoveredOnly') }}</Chip>
    </div>

    <div v-if="views.loadError.value" class="rounded-lg border border-destructive/40 bg-destructive/5 p-4 text-sm text-destructive">{{ views.loadError.value }}</div>

    <SkeletonTable v-if="showSkeleton" :columns="6" :toolbar="false" />
    <template v-else-if="matrix">
      <div v-if="matrix.machineGroups.length === 0" class="rounded-lg border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
        {{ t('people.dedications.noMachineGroups') }} <NuxtLink to="/dashboard/machine-groups" class="underline">{{ t('people.dedications.createHierarchy') }}</NuxtLink> {{ t('people.dedications.createHierarchyAfter') }}
      </div>
      <div v-else-if="mode === 'groups' && matrix.personnelGroups.length === 0" class="rounded-lg border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
        {{ t('people.dedications.noTeams') }} <NuxtLink to="/dashboard/personnel-groups" class="underline">{{ t('people.dedications.createTeam') }}</NuxtLink> {{ t('people.dedications.createTeamAfter') }}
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
        <span class="inline-flex items-center gap-1.5"><span class="inline-block w-5 h-3 rounded bg-primary" />{{ t('people.dedications.legendDirect') }}</span>
        <span class="inline-flex items-center gap-1.5"><span class="inline-block w-5 h-3 rounded border border-dashed border-border" />{{ t('people.dedications.legendInherited') }}</span>
        <span v-if="mode === 'technicians'" class="inline-flex items-center gap-1.5"><span class="inline-block w-5 h-3 rounded bg-muted" />{{ t('people.dedications.legendThroughTeam') }}</span>
        <span v-if="canManage">{{ t('people.dedications.hintManage') }}</span>
        <span v-else>{{ t('people.dedications.hintReadOnly') }}</span>
      </div>
    </template>

    <StationCoverageLookup :initial-machine-id="stationId" />

    <ConfirmActionDialog
      :open="!!pendingRemoval"
      :title="t('people.dedications.removeTitle', { target: pendingRemoval?.targetName ?? '', group: pendingGroupName })"
      :description="t('people.dedications.removeDescription')"
      :confirm-label="t('people.dedications.remove')"
      :busy="views.busy.value"
      @update:open="v => { if (!v) pendingRemoval = null }"
      @confirm="confirmRemoval"
    />
  </div>
</template>
