<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import {
  UsersRound, ArrowLeft, Pencil, Trash2, UserPlus, UserMinus, FolderTree, Plus, X, Cpu, Clock, Grid3x3
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import { NativeSelect, NativeSelectOption } from '~/components/ui/native-select'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'
import GroupingViewNav from '~/components/groups/GroupingViewNav.vue'
import { useGroupingViews, errorText } from '~/composables/useGroupingViews'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { listItemContext } from '~/utils/contextMenuActions'
import { DISCIPLINE_OPTIONS, SHIFT_PATTERN_SUGGESTIONS, disciplineName, initials, matrixRows } from '~/utils/dedicationMatrix'
import type { PersonnelGroupDetail, PersonnelGroupMember } from '~/types/groups'

definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const router = useRouter()
const groupId = computed(() => String(route.params.id))

const views = useGroupingViews()
const { matrix, candidates, canManage } = views
const detail = ref<PersonnelGroupDetail | null>(null)
const notFound = ref(false)
const loadError = ref<string | null>(null)
const { showSkeleton, track } = useInitialLoad(() => !!detail.value)

async function loadDetail() {
  try {
    detail.value = await $fetch<PersonnelGroupDetail>(`/api/personnel/groups/${encodeURIComponent(groupId.value)}`)
    notFound.value = false
    loadError.value = null
  } catch (caught) {
    const status = (caught as any)?.statusCode ?? (caught as any)?.response?.status
    if (status === 404) notFound.value = true
    else loadError.value = errorText(caught, 'Could not load the group')
  }
}

async function loadAll() {
  await Promise.all([
    // The people picker needs the group's organisation: an organisation's group accepts only its members.
    loadDetail().then(() => (canManage.value && detail.value ? views.loadCandidates(detail.value.organizationId) : undefined)),
    views.loadMatrix().catch(() => { matrix.value = null })
  ])
}
onMounted(() => { track(loadAll()) })
watch(groupId, () => { detail.value = null; track(loadAll()) })
// The role can arrive after mount (session restore): load the people picker then.
watch(canManage, (may) => { if (may && detail.value && candidates.value.length === 0) views.loadCandidates(detail.value.organizationId) })

// Edit
const editing = ref(false)
const form = ref({ name: '', description: '', discipline: 99, shiftPattern: '' })
function startEdit() {
  if (!detail.value) return
  form.value = {
    name: detail.value.name,
    description: detail.value.description || '',
    discipline: detail.value.discipline,
    shiftPattern: detail.value.shiftPattern || ''
  }
  editing.value = true
}
async function saveEdit() {
  const saved = await views.updateGroup(groupId.value, {
    name: form.value.name,
    description: form.value.description.trim() || null,
    discipline: Number(form.value.discipline),
    shiftPattern: form.value.shiftPattern.trim() || null
  })
  if (saved) {
    editing.value = false
    await loadDetail()
  }
}

// Members
const memberSearch = ref('')
const newMemberId = ref('')
const availableCandidates = computed(() => {
  const inGroup = new Set(detail.value?.memberUserIds ?? [])
  const q = memberSearch.value.trim().toLowerCase()
  return candidates.value
    .filter(c => !inGroup.has(c.id))
    .filter(c => !q || c.name.toLowerCase().includes(q) || (c.email || '').toLowerCase().includes(q) || (c.role || '').toLowerCase().includes(q))
    .sort((a, b) => a.name.localeCompare(b.name))
})
async function addMember() {
  const candidate = candidates.value.find(c => c.id === newMemberId.value)
  if (!candidate) return
  const updated = await views.addMember(groupId.value, candidate.id, candidate.name)
  if (updated) {
    detail.value = updated
    newMemberId.value = ''
    memberSearch.value = ''
    views.loadMatrix().catch(() => {})
  }
}
async function removeMember(member: PersonnelGroupMember) {
  const updated = await views.removeMember(groupId.value, member.userId)
  if (updated) {
    detail.value = updated
    views.loadMatrix().catch(() => {})
  }
}
function memberContext(member: PersonnelGroupMember) {
  return {
    ...listItemContext('Team member', { id: member.userId, name: member.userName || member.userId, code: member.email || undefined }, [
      { id: 'remove', label: 'Remove from Group', icon: 'delete' as const, danger: true, disabled: !canManage.value, run: () => removeMember(member) }
    ]),
    link: `/dashboard/users/${encodeURIComponent(member.userId)}`
  }
}

// Dedications (board cells of this team: direct and inherited)
const coverage = computed(() => {
  if (!matrix.value) return []
  const rows = matrixRows(matrix.value.machineGroups)
  const cells = matrix.value.cells.filter(c => c.targetType === 'group' && c.targetId === groupId.value)
  const byGroup = new Map(cells.map(c => [c.machineGroupId, c]))
  return rows.filter(r => byGroup.has(r.group.id)).map(r => ({ ...r, cell: byGroup.get(r.group.id)! }))
})
const directCount = computed(() => coverage.value.filter(c => c.cell.isDirect).length)
const newDedicationGroupId = ref('')
const dedicationOptions = computed(() => {
  if (!matrix.value) return []
  const direct = new Set(coverage.value.filter(c => c.cell.isDirect).map(c => c.group.id))
  return matrixRows(matrix.value.machineGroups).filter(r => !direct.has(r.group.id))
})
async function addDedication() {
  if (!newDedicationGroupId.value || !detail.value) return
  const ok = await views.dedicate(newDedicationGroupId.value, 'group', groupId.value, detail.value.name)
  if (ok) {
    newDedicationGroupId.value = ''
    await Promise.all([views.loadMatrix(), loadDetail()])
  }
}
async function removeDedication(machineGroupId: string) {
  const ok = await views.undedicate(machineGroupId, 'group', groupId.value)
  if (ok) await Promise.all([views.loadMatrix(), loadDetail()])
}
function coverageContext(row: { group: { id: string; name: string }; cell: { isDirect: boolean } }) {
  return {
    ...listItemContext('Dedication', { id: row.group.id, name: row.group.name }, [
      { id: 'remove', label: 'Remove Dedication', icon: 'delete' as const, danger: true, disabled: !canManage.value || !row.cell.isDirect, run: () => removeDedication(row.group.id) }
    ]),
    link: `/dashboard/machine-groups/${row.group.id}`
  }
}

// Delete
const confirmDelete = ref(false)
async function deleteGroup() {
  const ok = await views.deleteGroup(groupId.value)
  confirmDelete.value = false
  if (ok) router.push('/dashboard/personnel-groups')
}

const formatDate = (iso?: string) => iso ? new Date(iso).toLocaleDateString() : '–'
const roleLabel = (role: string) => role === 'primary' ? 'Primary team' : role === 'escalation' ? 'Escalation' : 'Maintenance team'
</script>

<template>
  <div class="space-y-6 pb-12">
    <div class="flex flex-col lg:flex-row lg:items-end justify-between gap-4 border-b border-border pb-5">
      <div class="min-w-0">
        <div class="flex items-center gap-2 text-xs font-bold uppercase tracking-wider text-violet-600 dark:text-violet-400 mb-1">
          <NuxtLink to="/dashboard" class="hover:underline">Dashboard</NuxtLink>
          <span class="text-muted-foreground/60">/</span>
          <NuxtLink to="/dashboard/personnel-groups" class="hover:underline">Personnel Groups</NuxtLink>
          <span class="text-muted-foreground/60">/</span>
          <span class="text-muted-foreground truncate">{{ detail?.name ?? '…' }}</span>
        </div>
        <h1 class="text-2xl font-black tracking-tight text-foreground flex items-center gap-3">
          <div class="p-2 rounded-xl bg-violet-500/10 text-violet-600 dark:text-violet-400 border border-violet-500/20">
            <UsersRound class="h-6 w-6" />
          </div>
          <span class="truncate" data-testid="group-title">{{ detail?.name ?? 'Personnel group' }}</span>
        </h1>
        <div v-if="detail" class="flex flex-wrap items-center gap-2 mt-2 text-xs text-muted-foreground">
          <Badge variant="outline">{{ disciplineName(detail.discipline) }}</Badge>
          <span class="inline-flex items-center gap-1"><Clock class="size-3.5" />{{ detail.shiftPattern || 'No shift pattern' }}</span>
          <span>· {{ detail.members.length }} members</span>
          <span>· {{ detail.organizationId ? 'Organisation group' : 'Global group' }}</span>
        </div>
        <GroupingViewNav current="personnel-groups" class="mt-3" />
      </div>
      <div class="flex items-center gap-2">
        <NuxtLink to="/dashboard/personnel-groups">
          <Button variant="outline" size="sm" class="rounded-xl text-xs"><ArrowLeft class="w-3.5 h-3.5 mr-1.5" />All groups</Button>
        </NuxtLink>
        <NuxtLink :to="{ path: '/dashboard/dedications', query: { team: groupId } }">
          <Button variant="outline" size="sm" class="rounded-xl text-xs"><Grid3x3 class="w-3.5 h-3.5 mr-1.5" />On the board</Button>
        </NuxtLink>
        <template v-if="canManage && detail">
          <Button variant="outline" size="sm" class="rounded-xl text-xs" @click="startEdit"><Pencil class="w-3.5 h-3.5 mr-1.5" />Edit</Button>
          <Button variant="outline" size="sm" class="rounded-xl text-xs text-destructive" @click="confirmDelete = true"><Trash2 class="w-3.5 h-3.5 mr-1.5" />Delete</Button>
        </template>
      </div>
    </div>

    <SkeletonPanes v-if="showSkeleton" layout="detail" />
    <div v-else-if="notFound" class="rounded-xl border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
      This personnel group does not exist or belongs to another organisation.
    </div>
    <div v-else-if="loadError && !detail" class="rounded-xl border border-destructive/40 bg-destructive/5 p-4 text-sm text-destructive">{{ loadError }}</div>
    <template v-else-if="detail">
      <form v-if="editing" class="rounded-xl border border-border bg-card p-4 grid grid-cols-1 md:grid-cols-4 gap-3 items-end" @submit.prevent="saveEdit">
        <label class="space-y-1 text-xs font-medium md:col-span-2">
          <span>Name</span>
          <Input v-model="form.name" required />
        </label>
        <label class="space-y-1 text-xs font-medium">
          <span>Discipline</span>
          <NativeSelect v-model="form.discipline" class="w-full">
            <NativeSelectOption v-for="d in DISCIPLINE_OPTIONS" :key="d.value" :value="d.value">{{ d.label }}</NativeSelectOption>
          </NativeSelect>
        </label>
        <label class="space-y-1 text-xs font-medium">
          <span>Shift pattern</span>
          <Input v-model="form.shiftPattern" list="shift-pattern-edit" />
          <datalist id="shift-pattern-edit"><option v-for="s in SHIFT_PATTERN_SUGGESTIONS" :key="s" :value="s" /></datalist>
        </label>
        <label class="space-y-1 text-xs font-medium md:col-span-3">
          <span>Description</span>
          <Input v-model="form.description" />
        </label>
        <div class="flex gap-2 justify-end">
          <Button type="button" variant="outline" size="sm" @click="editing = false">Cancel</Button>
          <Button type="submit" size="sm" :disabled="!form.name.trim() || views.busy.value">Save</Button>
        </div>
      </form>

      <p v-if="detail.description" class="text-sm text-muted-foreground">{{ detail.description }}</p>

      <div class="grid grid-cols-1 xl:grid-cols-5 gap-4">
        <!-- Members -->
        <section class="xl:col-span-3 rounded-xl border border-border bg-card" aria-labelledby="members-heading">
          <header class="flex items-center justify-between px-4 py-3 border-b border-border">
            <h2 id="members-heading" class="text-sm font-semibold flex items-center gap-2"><UsersRound class="size-4" />Members</h2>
            <span class="text-xs text-muted-foreground tabular-nums">{{ detail.members.length }}</span>
          </header>
          <div v-if="canManage" class="flex flex-col sm:flex-row gap-2 p-3 border-b border-border bg-muted/20">
            <Input v-model="memberSearch" placeholder="Filter people" class="sm:w-48" aria-label="Filter people" />
            <NativeSelect v-model="newMemberId" class="flex-1 w-full" aria-label="Person to add" data-testid="member-picker">
              <NativeSelectOption value="">Choose a person…</NativeSelectOption>
              <NativeSelectOption v-for="c in availableCandidates" :key="c.id" :value="c.id">
                {{ c.name }}{{ c.role ? ` · ${c.role}` : '' }}{{ c.isOutOfOffice ? ' · out of office' : '' }}
              </NativeSelectOption>
            </NativeSelect>
            <Button size="sm" :disabled="!newMemberId || views.busy.value" data-testid="add-member" @click="addMember">
              <UserPlus class="size-3.5 mr-1.5" />Add
            </Button>
          </div>
          <ul v-if="detail.members.length" class="divide-y divide-border">
            <li v-for="m in detail.members" :key="m.userId" v-ctx="memberContext(m)" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/30" data-testid="member-row">
              <span class="inline-flex size-8 items-center justify-center rounded-full bg-violet-500/15 text-violet-700 dark:text-violet-300 text-xs font-bold">{{ initials(m.userName || m.userId) }}</span>
              <div class="min-w-0 flex-1">
                <NuxtLink :to="`/dashboard/users/${encodeURIComponent(m.userId)}`" class="text-sm font-medium hover:underline truncate block">{{ m.userName || m.userId }}</NuxtLink>
                <div class="text-xs text-muted-foreground truncate">{{ m.email || m.userId }}<span v-if="m.role"> · {{ m.role }}</span></div>
              </div>
              <span class="hidden sm:block text-xs text-muted-foreground">since {{ formatDate(m.joinedAt) }}</span>
              <Button v-if="canManage" variant="ghost" size="icon" class="size-8" :aria-label="`Remove ${m.userName || m.userId}`" :disabled="views.busy.value" @click="removeMember(m)">
                <UserMinus class="size-4" />
              </Button>
            </li>
          </ul>
          <p v-else class="p-6 text-center text-sm text-muted-foreground">No members yet.</p>
        </section>

        <!-- Dedications -->
        <section class="xl:col-span-2 space-y-4" aria-labelledby="dedications-heading">
          <div class="rounded-xl border border-border bg-card">
            <header class="flex items-center justify-between px-4 py-3 border-b border-border">
              <h2 id="dedications-heading" class="text-sm font-semibold flex items-center gap-2"><FolderTree class="size-4" />Machine groups</h2>
              <span v-if="matrix" class="text-xs text-muted-foreground">{{ directCount }} direct · {{ coverage.length - directCount }} inherited</span>
            </header>
            <div v-if="canManage && matrix" class="flex gap-2 p-3 border-b border-border bg-muted/20">
              <NativeSelect v-model="newDedicationGroupId" class="flex-1 w-full" aria-label="Machine group to dedicate" data-testid="dedication-picker">
                <NativeSelectOption value="">Dedicate to machine group…</NativeSelectOption>
                <NativeSelectOption v-for="r in dedicationOptions" :key="r.group.id" :value="r.group.id">
                  {{ '\u00a0\u00a0'.repeat(r.depth) }}{{ r.group.name }} ({{ r.group.groupType }})
                </NativeSelectOption>
              </NativeSelect>
              <Button size="sm" :disabled="!newDedicationGroupId || views.busy.value" @click="addDedication"><Plus class="size-3.5 mr-1" />Add</Button>
            </div>
            <p v-if="!matrix" class="p-4 text-sm text-muted-foreground">The dedications board is unavailable.</p>
            <ul v-else-if="coverage.length" class="divide-y divide-border">
              <li v-for="row in coverage" :key="row.group.id" v-ctx="coverageContext(row)" class="flex items-center gap-2 px-4 py-2" :style="{ paddingLeft: `${1 + row.depth * 0.75}rem` }" data-testid="coverage-row">
                <NuxtLink :to="`/dashboard/machine-groups/${row.group.id}`" class="text-sm hover:underline truncate flex-1">{{ row.group.name }}</NuxtLink>
                <Badge :variant="row.cell.isDirect ? 'default' : 'outline'" class="text-[10px]">
                  {{ row.cell.isDirect ? 'Direct' : `via ${row.cell.sourceMachineGroupName}` }}
                </Badge>
                <Button v-if="canManage && row.cell.isDirect" variant="ghost" size="icon" class="size-7" :aria-label="`Remove dedication to ${row.group.name}`" @click="removeDedication(row.group.id)">
                  <X class="size-3.5" />
                </Button>
              </li>
            </ul>
            <p v-else class="p-4 text-sm text-muted-foreground">Not dedicated to any machine group.</p>
          </div>

          <div class="rounded-xl border border-border bg-card">
            <header class="px-4 py-3 border-b border-border text-sm font-semibold">Delegation recipes</header>
            <ul v-if="detail.recipeDedications.length" class="divide-y divide-border">
              <li v-for="r in detail.recipeDedications" :key="r.recipeId" class="px-4 py-2.5 space-y-1">
                <div class="flex items-center gap-2">
                  <span class="text-sm font-medium truncate flex-1">{{ r.recipeName }}</span>
                  <Badge variant="outline" class="text-[10px]">{{ roleLabel(r.role) }}</Badge>
                  <Badge v-if="!r.isActive" variant="secondary" class="text-[10px]">Inactive</Badge>
                </div>
                <div class="text-xs text-muted-foreground">
                  {{ disciplineName(r.discipline) }}<span v-if="r.technology"> · {{ r.technology }}</span>
                  <span v-if="r.machineGroups.length"> · {{ r.machineGroups.map(g => g.name).join(', ') }}</span>
                  <span v-else> · no machine group</span>
                </div>
              </li>
            </ul>
            <p v-else class="p-4 text-sm text-muted-foreground">No delegation recipe routes work to this group.</p>
          </div>

          <div v-if="detail.machineDedications.length" class="rounded-xl border border-border bg-card">
            <header class="px-4 py-3 border-b border-border text-sm font-semibold flex items-center gap-2"><Cpu class="size-4" />Directly dedicated stations</header>
            <ul class="divide-y divide-border">
              <li v-for="d in detail.machineDedications" :key="d.ruleId" class="px-4 py-2 flex items-center gap-2 text-sm">
                <NuxtLink :to="{ path: '/dashboard/machines', query: { id: d.machineId } }" class="hover:underline flex-1 truncate">{{ d.customIdentifier || d.machineName }}</NuxtLink>
                <Badge variant="outline" class="text-[10px]">{{ d.technology }}</Badge>
              </li>
            </ul>
          </div>
        </section>
      </div>
    </template>

    <ConfirmActionDialog
      v-model:open="confirmDelete"
      :title="`Delete ${detail?.name ?? 'group'}?`"
      description="Members are removed from the group. A group that delegation recipes still route work to cannot be deleted."
      :busy="views.busy.value"
      @confirm="deleteGroup"
    />
  </div>
</template>
