<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { UsersRound, Plus, Search, FolderTree, RefreshCw, Clock } from 'lucide-vue-next'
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
    { label: 'Teams', value: groups.value.length },
    { label: 'People in teams', value: people.size },
    { label: 'Teams with dedications', value: matrix.value ? dedicated : '–' },
    { label: 'Teams without members', value: groups.value.filter(g => g.members.length === 0).length }
  ]
})

const load = () => views.loadAll({ groups: true, matrix: true })
onMounted(() => { track(load()) })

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
    ...listItemContext('Personnel group', { id: g.id, name: g.name }, [
      { id: 'delete', label: 'Delete Group', icon: 'delete' as const, danger: true, disabled: !canManage.value, run: () => { pendingDelete.value = g } }
    ]),
    link: `/dashboard/personnel-groups/${g.id}`
  }
}
</script>

<template>
  <div class="space-y-6 pb-12">
    <div class="flex flex-col lg:flex-row lg:items-end justify-between gap-4 border-b border-border pb-5">
      <div>
        <div class="flex items-center gap-2 text-xs font-bold uppercase tracking-wider text-violet-600 dark:text-violet-400 mb-1">
          <NuxtLink to="/dashboard" class="hover:underline">Dashboard</NuxtLink>
          <span class="text-muted-foreground/60">/</span>
          <span class="text-muted-foreground">Personnel Groups</span>
        </div>
        <h1 class="text-2xl font-black tracking-tight text-foreground flex items-center gap-3">
          <div class="p-2 rounded-xl bg-violet-500/10 text-violet-600 dark:text-violet-400 border border-violet-500/20">
            <UsersRound class="h-6 w-6" />
          </div>
          <span>Personnel Groups</span>
        </h1>
        <p class="text-sm text-muted-foreground mt-1">
          Maintenance teams and shift crews, who is in them and which machine groups they are dedicated to.
        </p>
        <GroupingViewNav current="personnel-groups" class="mt-3" />
      </div>
      <div class="flex items-center gap-2">
        <Button variant="outline" size="sm" class="rounded-xl text-xs" :disabled="views.loading.value" @click="load">
          <RefreshCw class="w-3.5 h-3.5 mr-1.5" :class="views.loading.value ? 'animate-spin' : ''" />
          Refresh
        </Button>
        <Button v-if="canManage" size="sm" class="rounded-xl text-xs" data-testid="create-group" @click="openCreate">
          <Plus class="w-3.5 h-3.5 mr-1.5" />
          New Group
        </Button>
      </div>
    </div>

    <SkeletonStatTiles v-if="showSkeleton" />
    <div v-else class="grid grid-cols-2 lg:grid-cols-4 gap-3">
      <div v-for="s in stats" :key="s.label" class="rounded-xl border border-border bg-card p-4">
        <div class="text-xs text-muted-foreground">{{ s.label }}</div>
        <div class="text-2xl font-bold text-foreground tabular-nums">{{ s.value }}</div>
      </div>
    </div>

    <div class="flex flex-col sm:flex-row gap-2">
      <div class="relative flex-1">
        <Search class="absolute left-3 top-1/2 -translate-y-1/2 size-4 text-muted-foreground" />
        <Input v-model="search" placeholder="Search teams or members" class="pl-9" aria-label="Search teams or members" />
      </div>
      <NativeSelect v-model="disciplineFilter" aria-label="Discipline" class="sm:w-44">
        <NativeSelectOption value="all">All disciplines</NativeSelectOption>
        <NativeSelectOption v-for="d in DISCIPLINE_OPTIONS" :key="d.value" :value="String(d.value)">{{ d.label }}</NativeSelectOption>
      </NativeSelect>
      <NativeSelect v-model="shiftFilter" aria-label="Shift pattern" class="sm:w-44">
        <NativeSelectOption value="all">All shifts</NativeSelectOption>
        <NativeSelectOption v-for="s in shiftPatterns" :key="s" :value="s">{{ s }}</NativeSelectOption>
      </NativeSelect>
    </div>

    <div v-if="views.loadError.value" class="rounded-xl border border-destructive/40 bg-destructive/5 p-4 text-sm text-destructive">
      {{ views.loadError.value }}
    </div>

    <SkeletonCardGrid v-if="showSkeleton" />
    <div v-else-if="filtered.length === 0" class="rounded-xl border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
      {{ groups.length === 0 ? 'No personnel groups yet.' : 'No group matches the filters.' }}
    </div>
    <div v-else class="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-3 gap-4" data-testid="personnel-group-grid">
      <NuxtLink
        v-for="g in filtered"
        :key="g.id"
        v-ctx="groupContext(g)"
        :to="`/dashboard/personnel-groups/${g.id}`"
        class="group rounded-xl border border-border bg-card p-4 flex flex-col gap-3 hover:border-primary/40 hover:shadow-sm transition-all"
        data-testid="personnel-group-card"
      >
        <div class="flex items-start justify-between gap-2">
          <div class="min-w-0">
            <div class="font-semibold text-foreground truncate group-hover:text-primary">{{ g.name }}</div>
            <div class="text-xs text-muted-foreground line-clamp-2">{{ g.description || 'No description' }}</div>
          </div>
          <Badge variant="outline" class="shrink-0 text-[10px]">{{ disciplineName(g.discipline) }}</Badge>
        </div>
        <div class="flex items-center gap-2 text-xs text-muted-foreground">
          <Clock class="size-3.5" />
          <span>{{ g.shiftPattern || 'No shift pattern' }}</span>
          <span class="ml-auto tabular-nums">{{ g.members.length }} {{ g.members.length === 1 ? 'member' : 'members' }}</span>
        </div>
        <AvatarStack :people="g.members" />
        <div class="border-t border-border pt-3 mt-auto">
          <div class="flex items-center gap-1.5 text-[11px] font-semibold uppercase tracking-wide text-muted-foreground mb-1.5">
            <FolderTree class="size-3.5" />
            Dedicated to
            <span v-if="matrix" class="ml-auto normal-case font-normal">{{ coveredMachineGroupCount(matrix, g.id) }} groups covered</span>
          </div>
          <div class="flex flex-wrap gap-1">
            <Badge
              v-for="mg in directMachineGroupsOf(matrix, g.id).slice(0, 4)"
              :key="mg.id"
              variant="secondary"
              class="text-[10px]"
            >{{ mg.name }}</Badge>
            <span v-if="directMachineGroupsOf(matrix, g.id).length > 4" class="text-[10px] text-muted-foreground">
              +{{ directMachineGroupsOf(matrix, g.id).length - 4 }} more
            </span>
            <span v-if="matrix && directMachineGroupsOf(matrix, g.id).length === 0" class="text-xs text-muted-foreground italic">No machine-group dedication</span>
            <span v-if="!matrix" class="text-xs text-muted-foreground italic">Dedications unavailable</span>
          </div>
        </div>
      </NuxtLink>
    </div>

    <Dialog v-model:open="createOpen">
      <DialogContent class="sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>New personnel group</DialogTitle>
          <DialogDescription>The group belongs to your organisation. Add members on its page.</DialogDescription>
        </DialogHeader>
        <form class="space-y-3" @submit.prevent="submitCreate">
          <label class="block space-y-1 text-xs font-medium">
            <span>Name</span>
            <Input v-model="form.name" required placeholder="e.g. Controls Shift A" data-testid="group-name" />
          </label>
          <div class="grid grid-cols-2 gap-3">
            <label class="block space-y-1 text-xs font-medium">
              <span>Discipline</span>
              <NativeSelect v-model="form.discipline" class="w-full">
                <NativeSelectOption v-for="d in DISCIPLINE_OPTIONS" :key="d.value" :value="d.value">{{ d.label }}</NativeSelectOption>
              </NativeSelect>
            </label>
            <label class="block space-y-1 text-xs font-medium">
              <span>Shift pattern</span>
              <Input v-model="form.shiftPattern" list="shift-pattern-suggestions" placeholder="Shift 1" />
              <datalist id="shift-pattern-suggestions">
                <option v-for="s in SHIFT_PATTERN_SUGGESTIONS" :key="s" :value="s" />
              </datalist>
            </label>
          </div>
          <label class="block space-y-1 text-xs font-medium">
            <span>Description</span>
            <Input v-model="form.description" placeholder="Optional" />
          </label>
          <DialogFooter>
            <Button type="button" variant="outline" size="sm" @click="createOpen = false">Cancel</Button>
            <Button type="submit" size="sm" :disabled="!form.name.trim() || views.busy.value">Create</Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>

    <ConfirmActionDialog
      :open="!!pendingDelete"
      :title="`Delete ${pendingDelete?.name ?? 'group'}?`"
      description="Members are removed from the group. A group that delegation recipes still route work to cannot be deleted."
      :busy="views.busy.value"
      @update:open="v => { if (!v) pendingDelete = null }"
      @confirm="confirmDelete"
    />
  </div>
</template>
