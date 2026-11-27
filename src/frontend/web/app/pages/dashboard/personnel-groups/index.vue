<script setup lang="ts">
import { enumLabel } from '~/utils/enumLabels'
import { computed, onMounted, ref } from 'vue'
import { UsersRound, Plus, Search, FolderTree, RefreshCw, Clock, LayoutGrid, Rows3 } from 'lucide-vue-next'
import { SegmentedControl } from '~/components/ui/segmented-control'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import type { TableSort } from '~/utils/dataTable'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import { NativeSelect, NativeSelectOption } from '~/components/ui/native-select'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import GroupingViewNav from '~/components/groups/GroupingViewNav.vue'
import AvatarStack from '~/components/groups/AvatarStack.vue'
import { useGroupingViews } from '~/composables/useGroupingViews'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { listItemContext } from '~/utils/contextMenuActions'
import {
  DISCIPLINE_OPTIONS, SHIFT_PATTERN_SUGGESTIONS, coveredMachineGroupCount, directMachineGroupsOf, disciplineName
} from '~/utils/dedicationMatrix'
import type { PersonnelGroup } from '~/types/groups'
import { hasMessage, useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

definePageMeta({ layout: 'shadcn-dashboard' })

const views = useGroupingViews()
const { groups, matrix, canManage } = views
const { showSkeleton, track } = useInitialLoad(() => groups.value.length > 0)

const search = ref('')
const disciplineFilter = ref<string>('all')
const shiftFilter = ref<string>('all')

const shiftPatterns = computed(() => [...new Set(groups.value.map(g => g.shiftPattern).filter((s): s is string => !!s))].sort())

const filtered = computed(() => {
  const q = search.value.trim().toLowerCase()
  return groups.value.filter(g =>
    (disciplineFilter.value === 'all' || String(g.discipline) === disciplineFilter.value) &&
    (shiftFilter.value === 'all' || (g.shiftPattern || '') === shiftFilter.value) &&
    (!q || g.name.toLowerCase().includes(q) || (g.description || '').toLowerCase().includes(q) ||
      g.members.some(m => (m.userName || m.userId).toLowerCase().includes(q))))
})

const stats = computed(() => {
  const people = new Set(groups.value.flatMap(g => g.memberUserIds))
  const dedicated = groups.value.filter(g => directMachineGroupsOf(matrix.value, g.id).length > 0).length
  return [
    { label: t('people.groups.stats.teams'), value: groups.value.length },
    { label: t('people.groups.stats.people'), value: people.size },
    { label: t('people.groups.stats.withDedications'), value: matrix.value ? dedicated : '–' },
    { label: t('people.groups.stats.withoutMembers'), value: groups.value.filter(g => g.members.length === 0).length }
  ]
})

// The list is a table by default, like the other lists; the cards stay one click away and the
// choice is remembered on this device.
type GroupView = 'table' | 'cards'
const VIEW_KEY = 'heimdall_personnel_groups_view'
const view = ref<GroupView>('table')
const VIEW_OPTIONS = computed(() => [
  { value: 'table' as const, label: t('people.groups.view.table'), icon: Rows3 },
  { value: 'cards' as const, label: t('people.groups.view.cards'), icon: LayoutGrid }
])
/** Discipline name in the current language; a name the catalogue does not know is shown as stored. */
const disciplineText = (value: number | string | null | undefined) => {
  const name = disciplineName(value)
  return hasMessage(`people.discipline.${name}`) ? tEnum('people.discipline', name) : name
}
const disciplineOptions = computed(() => DISCIPLINE_OPTIONS.map(d => ({ value: d.value, label: tEnum('people.discipline', d.label) })))
function setView(next: GroupView) {
  view.value = next
  try { localStorage.setItem(VIEW_KEY, next) } catch { /* storage unavailable: the choice lasts for this visit */ }
}
const sort = ref<TableSort | null>({ key: 'name', dir: 'asc' })
const groupTo = (g: PersonnelGroup) => `/dashboard/personnel-groups/${g.id}`
const columns = computed<DataTableColumn<PersonnelGroup>[]>(() => [
  { key: 'name', label: t('people.groups.column.team'), sortable: true, class: 'min-w-56' },
  { key: 'discipline', label: t('people.groups.column.discipline'), sortable: true, sortValue: g => disciplineText(g.discipline) },
  { key: 'shiftPattern', label: t('people.groups.column.shift'), sortable: true, hideBelow: 'md' },
  { key: 'members', label: t('people.groups.column.members'), sortable: true, sortValue: g => g.members.length, align: 'right' },
  { key: 'dedications', label: t('people.groups.column.dedicatedTo'), sortable: true, sortValue: g => directMachineGroupsOf(matrix.value, g.id).length, hideBelow: 'lg' }
])

const load = () => views.loadAll({ groups: true, matrix: true })
onMounted(() => {
  try { if (localStorage.getItem(VIEW_KEY) === 'cards') view.value = 'cards' } catch { /* keep the table */ }
  track(load())
})

// Create dialog
const createOpen = ref(false)
const form = ref({ name: '', description: '', discipline: 99, shiftPattern: '' })
function openCreate() {
  form.value = { name: '', description: '', discipline: 99, shiftPattern: '' }
  createOpen.value = true
}
async function submitCreate() {
  if (!form.value.name.trim()) return
  const created = await views.createGroup({
    name: form.value.name.trim(),
    description: form.value.description.trim() || undefined,
    discipline: Number(form.value.discipline),
    shiftPattern: form.value.shiftPattern.trim() || undefined
  })
  if (created) {
    createOpen.value = false
    await load()
  }
}

// Delete
const pendingDelete = ref<PersonnelGroup | null>(null)
async function confirmDelete() {
  if (!pendingDelete.value) return
  const ok = await views.deleteGroup(pendingDelete.value.id)
  pendingDelete.value = null
  if (ok) await load()
}

function groupContext(g: PersonnelGroup) {
  return {
    ...listItemContext(t('people.groups.contextKind'), { id: g.id, name: g.name }, [
      { id: 'delete', label: t('people.groups.deleteAction'), icon: 'delete' as const, danger: true, disabled: !canManage.value, run: () => { pendingDelete.value = g } }
    ]),
    link: `/dashboard/personnel-groups/${g.id}`
  }
}
</script>

<template>
  <div class="space-y-6 pb-12">
    <div class="flex flex-col lg:flex-row lg:items-end justify-between gap-4 border-b border-border pb-5">
      <div>
        <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
          <UsersRound class="h-6 w-6 shrink-0 text-muted-foreground" />
          <span>{{ t('people.groups.title') }}</span>
        </h1>
        <p class="text-sm text-muted-foreground mt-1">
          {{ t('people.groups.subtitle') }}
        </p>
        <GroupingViewNav current="personnel-groups" class="mt-3" />
      </div>
      <div class="flex items-center gap-2">
        <Button variant="outline" size="sm" class="rounded-lg text-xs" :disabled="views.loading.value" @click="load">
          <RefreshCw class="w-3.5 h-3.5 mr-1.5" :class="views.loading.value ? 'animate-spin' : ''" />
          {{ t('people.groups.refresh') }}
        </Button>
        <Button v-if="canManage" size="sm" class="rounded-lg text-xs" data-testid="create-group" @click="openCreate">
          <Plus class="w-3.5 h-3.5 mr-1.5" />
          {{ t('people.groups.newGroup') }}
        </Button>
      </div>
    </div>

    <SkeletonStatTiles v-if="showSkeleton" />
    <div v-else class="grid grid-cols-2 lg:grid-cols-4 gap-3">
      <div v-for="s in stats" :key="s.label" class="rounded-lg border border-border bg-card p-4">
        <div class="text-xs text-muted-foreground">{{ s.label }}</div>
        <div class="text-2xl font-bold text-foreground tabular-nums">{{ s.value }}</div>
      </div>
    </div>

    <div class="flex flex-col sm:flex-row gap-2">
      <div class="relative flex-1">
        <Search class="absolute left-3 top-1/2 -translate-y-1/2 size-4 text-muted-foreground" />
        <Input v-model="search" :placeholder="t('people.groups.search')" class="pl-9" :aria-label="t('people.groups.search')" />
      </div>
      <NativeSelect v-model="disciplineFilter" :aria-label="t('people.groups.disciplineFilter')" class="sm:w-44">
        <NativeSelectOption value="all">{{ t('people.groups.allDisciplines') }}</NativeSelectOption>
        <NativeSelectOption v-for="d in disciplineOptions" :key="d.value" :value="String(d.value)">{{ d.label }}</NativeSelectOption>
      </NativeSelect>
      <NativeSelect v-model="shiftFilter" :aria-label="t('people.groups.shiftFilter')" class="sm:w-44">
        <NativeSelectOption value="all">{{ t('people.groups.allShifts') }}</NativeSelectOption>
        <NativeSelectOption v-for="s in shiftPatterns" :key="s" :value="s">{{ enumLabel(s) }}</NativeSelectOption>
      </NativeSelect>
      <SegmentedControl :model-value="view" :options="VIEW_OPTIONS" :aria-label="t('people.groups.view.label')" icon-only data-testid="group-view" @update:model-value="setView" />
    </div>

    <div v-if="views.loadError.value" class="rounded-lg border border-destructive/40 bg-destructive/5 p-4 text-sm text-destructive">
      {{ views.loadError.value }}
    </div>

    <SkeletonTable v-if="showSkeleton && view === 'table'" />
    <SkeletonCardGrid v-else-if="showSkeleton" />
    <div v-else-if="filtered.length === 0" class="rounded-lg border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
      {{ groups.length === 0 ? t('people.groups.empty') : t('people.groups.noMatch') }}
    </div>
    <div v-else-if="view === 'table'" class="rounded-lg border border-border bg-card overflow-hidden" data-testid="personnel-group-table">
      <DataTable v-model:sort="sort" :columns="columns" :rows="filtered" :row-to="groupTo" :caption="t('people.groups.caption')">
        <template #cell-name="{ row }">
          <NuxtLink v-ctx="groupContext(row)" :to="groupTo(row)" class="font-medium text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring">{{ row.name }}</NuxtLink>
          <span v-if="row.description" class="block text-xs text-muted-foreground line-clamp-1">{{ row.description }}</span>
        </template>
        <template #cell-discipline="{ row }">{{ disciplineText(row.discipline) }}</template>
        <template #cell-shiftPattern="{ row }">
          <span v-if="row.shiftPattern">{{ enumLabel(row.shiftPattern) }}</span>
          <span v-else class="text-muted-foreground">—</span>
        </template>
        <template #cell-members="{ row }"><span class="tabular-nums">{{ row.members.length }}</span></template>
        <template #cell-dedications="{ row }">
          <span v-if="!matrix" class="text-muted-foreground">{{ t('people.groups.unavailable') }}</span>
          <span v-else-if="directMachineGroupsOf(matrix, row.id).length === 0" class="text-muted-foreground">{{ t('people.groups.noDedication') }}</span>
          <span v-else>
            {{ directMachineGroupsOf(matrix, row.id).slice(0, 3).map(mg => mg.name).join(', ') }}<template v-if="directMachineGroupsOf(matrix, row.id).length > 3"> {{ t('people.groups.more', { count: directMachineGroupsOf(matrix, row.id).length - 3 }) }}</template>
            <span class="block text-xs text-muted-foreground tabular-nums">{{ t('people.groups.covered', { count: coveredMachineGroupCount(matrix, row.id) }) }}</span>
          </span>
        </template>
      </DataTable>
    </div>
    <div v-else class="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-3 gap-4" data-testid="personnel-group-grid">
      <NuxtLink
        v-for="g in filtered"
        :key="g.id"
        v-ctx="groupContext(g)"
        :to="`/dashboard/personnel-groups/${g.id}`"
        class="group rounded-lg border border-border bg-card p-4 flex flex-col gap-3 hover:border-primary/40 transition-colors"
        data-testid="personnel-group-card"
      >
        <div class="flex items-start justify-between gap-2">
          <div class="min-w-0">
            <div class="font-semibold text-foreground truncate group-hover:text-primary">{{ g.name }}</div>
            <div class="text-xs text-muted-foreground line-clamp-2">{{ g.description || t('people.groups.noDescription') }}</div>
          </div>
          <Badge variant="outline" class="shrink-0 text-2xs">{{ disciplineText(g.discipline) }}</Badge>
        </div>
        <div class="flex items-center gap-2 text-xs text-muted-foreground">
          <Clock class="size-3.5" />
          <span>{{ g.shiftPattern || t('people.groups.noShiftPattern') }}</span>
          <span class="ml-auto tabular-nums">{{ t('people.groups.memberCount', { count: g.members.length }) }}</span>
        </div>
        <AvatarStack :people="g.members" />
        <div class="border-t border-border pt-3 mt-auto">
          <div class="flex items-center gap-1.5 text-xs text-muted-foreground mb-1.5">
            <FolderTree class="size-3.5" />
            {{ t('people.groups.column.dedicatedTo') }}
            <span v-if="matrix" class="ml-auto">{{ t('people.groups.covered', { count: coveredMachineGroupCount(matrix, g.id) }) }}</span>
          </div>
          <div class="flex flex-wrap gap-1">
            <Badge
              v-for="mg in directMachineGroupsOf(matrix, g.id).slice(0, 4)"
              :key="mg.id"
              variant="secondary"
              class="text-2xs"
            >{{ mg.name }}</Badge>
            <span v-if="directMachineGroupsOf(matrix, g.id).length > 4" class="text-2xs text-muted-foreground">
              {{ t('people.groups.more', { count: directMachineGroupsOf(matrix, g.id).length - 4 }) }}
            </span>
            <span v-if="matrix && directMachineGroupsOf(matrix, g.id).length === 0" class="text-xs text-muted-foreground italic">{{ t('people.groups.noDedication') }}</span>
            <span v-if="!matrix" class="text-xs text-muted-foreground italic">{{ t('people.groups.dedicationsUnavailable') }}</span>
          </div>
        </div>
      </NuxtLink>
    </div>

    <Dialog v-model:open="createOpen">
      <DialogContent class="sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>{{ t('people.groups.createTitle') }}</DialogTitle>
          <DialogDescription>{{ t('people.groups.createDescription') }}</DialogDescription>
        </DialogHeader>
        <form class="space-y-3" @submit.prevent="submitCreate">
          <label class="block space-y-1 text-xs font-medium">
            <span>{{ t('people.groups.name') }}</span>
            <Input v-model="form.name" required :placeholder="t('people.groups.namePlaceholder')" data-testid="group-name" />
          </label>
          <div class="grid grid-cols-2 gap-3">
            <label class="block space-y-1 text-xs font-medium">
              <span>{{ t('people.groups.column.discipline') }}</span>
              <NativeSelect v-model="form.discipline" block>
                <NativeSelectOption v-for="d in disciplineOptions" :key="d.value" :value="d.value">{{ d.label }}</NativeSelectOption>
              </NativeSelect>
            </label>
            <label class="block space-y-1 text-xs font-medium">
              <span>{{ t('people.groups.shiftPattern') }}</span>
              <Input v-model="form.shiftPattern" list="shift-pattern-suggestions" :placeholder="t('people.groups.shiftPlaceholder')" />
              <datalist id="shift-pattern-suggestions">
                <option v-for="s in SHIFT_PATTERN_SUGGESTIONS" :key="s" :value="s" />
              </datalist>
            </label>
          </div>
          <label class="block space-y-1 text-xs font-medium">
            <span>{{ t('people.groups.description') }}</span>
            <Input v-model="form.description" :placeholder="t('people.groups.optional')" />
          </label>
          <DialogFooter>
            <Button type="button" variant="outline" size="sm" @click="createOpen = false">{{ t('people.groups.cancel') }}</Button>
            <Button type="submit" size="sm" :disabled="!form.name.trim() || views.busy.value">{{ t('people.groups.create') }}</Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>

    <ConfirmActionDialog
      :open="!!pendingDelete"
      :title="t('people.groups.deleteTitle', { name: pendingDelete?.name ?? t('people.groups.deleteFallback') })"
      :description="t('people.groups.deleteDescription')"
      :busy="views.busy.value"
      @update:open="v => { if (!v) pendingDelete = null }"
      @confirm="confirmDelete"
    />
  </div>
</template>
