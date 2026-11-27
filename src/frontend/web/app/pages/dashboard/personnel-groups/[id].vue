<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { formatDate } from '~/utils/dateFormat'
import { machinePath } from '~/utils/entityLinks'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { SearchableSelect } from '~/components/ui/searchable-select'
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
import { localizedRoleLabel as heimdallRoleLabel } from '~/utils/roleDisplay'
import { hasMessage, useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()
/** Discipline name in the current language; a name the catalogue does not know is shown as stored. */
const disciplineText = (value: number | string | null | undefined) => {
  const name = disciplineName(value)
  return hasMessage(`people.discipline.${name}`) ? tEnum('people.discipline', name) : name
}
const disciplineOptions = computed(() => DISCIPLINE_OPTIONS.map(d => ({ value: d.value, label: tEnum('people.discipline', d.label) })))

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
usePageBreadcrumb(() => detail.value?.name ?? '', { title: () => (detail.value ? t('people.groups.detail.tabTitle', { name: detail.value.name }) : t('people.groups.title')) })

async function loadDetail() {
  try {
    detail.value = await apiV1<PersonnelGroupDetail>(`Delegation/groups/${encodeURIComponent(groupId.value)}`)
    notFound.value = false
    loadError.value = null
  } catch (caught) {
    const status = (caught as any)?.statusCode ?? (caught as any)?.response?.status
    if (status === 404) notFound.value = true
    else loadError.value = errorText(caught, t('people.groups.detail.loadFailed'))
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
    ...listItemContext(t('people.groups.detail.memberKind'), { id: member.userId, name: member.userName || member.userId, code: member.email || undefined }, [
      { id: 'remove', label: t('people.groups.detail.removeFromGroup'), icon: 'delete' as const, danger: true, disabled: !canManage.value, run: () => removeMember(member) }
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
    ...listItemContext(t('people.groups.detail.dedicationKind'), { id: row.group.id, name: row.group.name }, [
      { id: 'remove', label: t('people.groups.detail.removeDedicationAction'), icon: 'delete' as const, danger: true, disabled: !canManage.value || !row.cell.isDirect, run: () => removeDedication(row.group.id) }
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

const roleLabel = (role: string) => t(role === 'primary' ? 'people.groups.detail.recipeRole.primary' : role === 'escalation' ? 'people.groups.detail.recipeRole.escalation' : 'people.groups.detail.recipeRole.maintenance')
</script>

<template>
  <div class="space-y-6 pb-12">
    <div class="flex flex-col lg:flex-row lg:items-end justify-between gap-4 border-b border-border pb-5">
      <div class="min-w-0">
        <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
          <UsersRound class="h-6 w-6 shrink-0 text-muted-foreground" />
          <span class="truncate" data-testid="group-title">{{ detail?.name ?? t('people.groups.detail.fallbackTitle') }}</span>
        </h1>
        <div v-if="detail" class="flex flex-wrap items-center gap-2 mt-2 text-xs text-muted-foreground">
          <Badge variant="outline">{{ disciplineText(detail.discipline) }}</Badge>
          <span class="inline-flex items-center gap-1"><Clock class="size-3.5" />{{ detail.shiftPattern || t('people.groups.noShiftPattern') }}</span>
          <span>· {{ t('people.groups.memberCount', { count: detail.members.length }) }}</span>
          <span>· {{ detail.organizationId ? t('people.groups.detail.organisationGroup') : t('people.groups.detail.globalGroup') }}</span>
        </div>
        <GroupingViewNav current="personnel-groups" class="mt-3" />
      </div>
      <div class="flex items-center gap-2">
        <NuxtLink to="/dashboard/personnel-groups">
          <Button variant="outline" size="sm" class="rounded-lg text-xs"><ArrowLeft class="w-3.5 h-3.5 mr-1.5" />{{ t('people.groups.detail.allGroups') }}</Button>
        </NuxtLink>
        <NuxtLink :to="{ path: '/dashboard/dedications', query: { team: groupId } }">
          <Button variant="outline" size="sm" class="rounded-lg text-xs"><Grid3x3 class="w-3.5 h-3.5 mr-1.5" />{{ t('people.groups.detail.onBoard') }}</Button>
        </NuxtLink>
        <template v-if="canManage && detail">
          <Button variant="outline" size="sm" class="rounded-lg text-xs" @click="startEdit"><Pencil class="w-3.5 h-3.5 mr-1.5" />{{ t('people.groups.detail.edit') }}</Button>
          <Button variant="outline" size="sm" class="rounded-lg text-xs text-destructive" @click="confirmDelete = true"><Trash2 class="w-3.5 h-3.5 mr-1.5" />{{ t('people.groups.detail.delete') }}</Button>
        </template>
      </div>
    </div>

    <SkeletonPanes v-if="showSkeleton" layout="detail" />
    <div v-else-if="notFound" class="rounded-lg border border-dashed border-border p-10 text-center text-sm text-muted-foreground">
      {{ t('people.groups.detail.notFound') }}
    </div>
    <div v-else-if="loadError && !detail" class="rounded-lg border border-destructive/40 bg-destructive/5 p-4 text-sm text-destructive">{{ loadError }}</div>
    <template v-else-if="detail">
      <form v-if="editing" class="rounded-lg border border-border bg-card p-4 grid grid-cols-1 md:grid-cols-4 gap-3 items-end" @submit.prevent="saveEdit">
        <label class="space-y-1 text-xs font-medium md:col-span-2">
          <span>{{ t('people.groups.name') }}</span>
          <Input v-model="form.name" required />
        </label>
        <label class="space-y-1 text-xs font-medium">
          <span>{{ t('people.groups.column.discipline') }}</span>
          <NativeSelect v-model="form.discipline" block>
            <NativeSelectOption v-for="d in disciplineOptions" :key="d.value" :value="d.value">{{ d.label }}</NativeSelectOption>
          </NativeSelect>
        </label>
        <label class="space-y-1 text-xs font-medium">
          <span>{{ t('people.groups.shiftPattern') }}</span>
          <Input v-model="form.shiftPattern" list="shift-pattern-edit" />
          <datalist id="shift-pattern-edit"><option v-for="s in SHIFT_PATTERN_SUGGESTIONS" :key="s" :value="s" /></datalist>
        </label>
        <label class="space-y-1 text-xs font-medium md:col-span-3">
          <span>{{ t('people.groups.description') }}</span>
          <Input v-model="form.description" />
        </label>
        <div class="flex gap-2 justify-end">
          <Button type="button" variant="outline" size="sm" @click="editing = false">{{ t('people.groups.cancel') }}</Button>
          <Button type="submit" size="sm" :disabled="!form.name.trim() || views.busy.value">{{ t('people.groups.save') }}</Button>
        </div>
      </form>

      <p v-if="detail.description" class="text-sm text-muted-foreground">{{ detail.description }}</p>

      <div class="grid grid-cols-1 xl:grid-cols-5 gap-4">
        <!-- Members -->
        <section class="xl:col-span-3 rounded-lg border border-border bg-card" aria-labelledby="members-heading">
          <header class="flex items-center justify-between px-4 py-3 border-b border-border">
            <h2 id="members-heading" class="text-sm font-semibold flex items-center gap-2"><UsersRound class="size-4" />{{ t('people.groups.detail.members') }}</h2>
            <span class="text-xs text-muted-foreground tabular-nums">{{ detail.members.length }}</span>
          </header>
          <div v-if="canManage" class="flex flex-col sm:flex-row gap-2 p-3 border-b border-border bg-muted/20">
            <Input v-model="memberSearch" :placeholder="t('people.groups.detail.filterPeople')" class="sm:w-48" :aria-label="t('people.groups.detail.filterPeople')" />
            <SearchableSelect
              v-model="newMemberId"
              :options="availableCandidates.map(c => ({ id: c.id, label: c.name, sublabel: [c.role ? heimdallRoleLabel(c.role) : '', c.isOutOfOffice ? t('people.groups.detail.outOfOffice') : ''].filter(Boolean).join(' · ') || undefined }))"
              :placeholder="t('people.groups.detail.choosePerson')"
              clearable
              empty-value=""
              size="sm"
              class="flex-1"
              :aria-label="t('people.groups.detail.personToAdd')"
              data-testid="member-picker"
            />
            <Button size="sm" :disabled="!newMemberId || views.busy.value" data-testid="add-member" @click="addMember">
              <UserPlus class="size-3.5 mr-1.5" />{{ t('people.groups.detail.add') }}
            </Button>
          </div>
          <ul v-if="detail.members.length" class="divide-y divide-border">
            <li v-for="m in detail.members" :key="m.userId" v-ctx="memberContext(m)" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/30" data-testid="member-row">
              <span class="inline-flex size-8 items-center justify-center rounded-full bg-muted text-foreground text-xs font-bold">{{ initials(m.userName || m.userId) }}</span>
              <div class="min-w-0 flex-1">
                <NuxtLink :to="`/dashboard/users/${encodeURIComponent(m.userId)}`" class="text-sm font-medium hover:underline truncate block">{{ m.userName || m.userId }}</NuxtLink>
                <div class="text-xs text-muted-foreground truncate">{{ m.email || m.userId }}<span v-if="m.role"> · {{ heimdallRoleLabel(m.role) }}</span></div>
              </div>
              <span class="hidden sm:block text-xs text-muted-foreground">{{ t('people.groups.detail.since', { date: formatDate(m.joinedAt) }) }}</span>
              <Button v-if="canManage" variant="ghost" size="icon" class="size-8" :aria-label="t('people.groups.detail.removeMember', { name: m.userName || m.userId })" :disabled="views.busy.value" @click="removeMember(m)">
                <UserMinus class="size-4" />
              </Button>
            </li>
          </ul>
          <p v-else class="p-6 text-center text-sm text-muted-foreground">{{ t('people.groups.detail.noMembers') }}</p>
        </section>

        <!-- Dedications -->
        <section class="xl:col-span-2 space-y-4" aria-labelledby="dedications-heading">
          <div class="rounded-lg border border-border bg-card">
            <header class="flex items-center justify-between px-4 py-3 border-b border-border">
              <h2 id="dedications-heading" class="text-sm font-semibold flex items-center gap-2"><FolderTree class="size-4" />{{ t('people.groups.detail.machineGroups') }}</h2>
              <span v-if="matrix" class="text-xs text-muted-foreground">{{ t('people.groups.detail.directInherited', { direct: directCount, inherited: coverage.length - directCount }) }}</span>
            </header>
            <div v-if="canManage && matrix" class="flex gap-2 p-3 border-b border-border bg-muted/20">
              <SearchableSelect
                v-model="newDedicationGroupId"
                :options="dedicationOptions.map(r => ({ id: r.group.id, label: `${'\u00a0\u00a0'.repeat(r.depth)}${r.group.name}`, sublabel: `${'\u00a0\u00a0'.repeat(r.depth)}${r.group.groupType}` }))"
                :placeholder="t('people.groups.detail.dedicatePlaceholder')"
                clearable
                empty-value=""
                size="sm"
                class="flex-1"
                :aria-label="t('people.groups.detail.dedicateLabel')"
                data-testid="dedication-picker"
              />
              <Button size="sm" :disabled="!newDedicationGroupId || views.busy.value" @click="addDedication"><Plus class="size-3.5 mr-1" />{{ t('people.groups.detail.add') }}</Button>
            </div>
            <p v-if="!matrix" class="p-4 text-sm text-muted-foreground">{{ t('people.groups.detail.boardUnavailable') }}</p>
            <ul v-else-if="coverage.length" class="divide-y divide-border">
              <li v-for="row in coverage" :key="row.group.id" v-ctx="coverageContext(row)" class="flex items-center gap-2 px-4 py-2" :style="{ paddingLeft: `${1 + row.depth * 0.75}rem` }" data-testid="coverage-row">
                <NuxtLink :to="`/dashboard/machine-groups/${row.group.id}`" class="text-sm hover:underline truncate flex-1">{{ row.group.name }}</NuxtLink>
                <Badge :variant="row.cell.isDirect ? 'default' : 'outline'" class="text-2xs">
                  {{ row.cell.isDirect ? t('people.groups.detail.direct') : t('people.groups.detail.via', { group: row.cell.sourceMachineGroupName }) }}
                </Badge>
                <Button v-if="canManage && row.cell.isDirect" variant="ghost" size="icon" class="size-7" :aria-label="t('people.groups.detail.removeDedication', { group: row.group.name })" @click="removeDedication(row.group.id)">
                  <X class="size-3.5" />
                </Button>
              </li>
            </ul>
            <p v-else class="p-4 text-sm text-muted-foreground">{{ t('people.groups.detail.notDedicated') }}</p>
          </div>

          <div class="rounded-lg border border-border bg-card">
            <header class="px-4 py-3 border-b border-border text-sm font-semibold">{{ t('people.groups.detail.recipes') }}</header>
            <ul v-if="detail.recipeDedications.length" class="divide-y divide-border">
              <li v-for="r in detail.recipeDedications" :key="r.recipeId" class="px-4 py-2.5 space-y-1">
                <div class="flex items-center gap-2">
                  <span class="text-sm font-medium truncate flex-1">{{ r.recipeName }}</span>
                  <Badge variant="outline" class="text-2xs">{{ roleLabel(r.role) }}</Badge>
                  <Badge v-if="!r.isActive" variant="secondary" class="text-2xs">{{ t('people.groups.detail.inactive') }}</Badge>
                </div>
                <div class="text-xs text-muted-foreground">
                  {{ disciplineText(r.discipline) }}<span v-if="r.technology"> · {{ r.technology }}</span>
                  <span v-if="r.machineGroups.length"> · {{ r.machineGroups.map(g => g.name).join(', ') }}</span>
                  <span v-else> · {{ t('people.groups.detail.noMachineGroup') }}</span>
                </div>
              </li>
            </ul>
            <p v-else class="p-4 text-sm text-muted-foreground">{{ t('people.groups.detail.noRecipes') }}</p>
          </div>

          <div v-if="detail.machineDedications.length" class="rounded-lg border border-border bg-card">
            <header class="px-4 py-3 border-b border-border text-sm font-semibold flex items-center gap-2"><Cpu class="size-4" />{{ t('people.groups.detail.stations') }}</header>
            <ul class="divide-y divide-border">
              <li v-for="d in detail.machineDedications" :key="d.ruleId" class="px-4 py-2 flex items-center gap-2 text-sm">
                <NuxtLink :to="machinePath(d.machineId)" class="hover:underline flex-1 truncate">{{ d.customIdentifier || d.machineName }}</NuxtLink>
                <Badge variant="outline" class="text-2xs">{{ d.technology }}</Badge>
              </li>
            </ul>
          </div>
        </section>
      </div>
    </template>

    <ConfirmActionDialog
      v-model:open="confirmDelete"
      :title="t('people.groups.deleteTitle', { name: detail?.name ?? t('people.groups.deleteFallback') })"
      :description="t('people.groups.deleteDescription')"
      :busy="views.busy.value"
      @confirm="deleteGroup"
    />
  </div>
</template>
