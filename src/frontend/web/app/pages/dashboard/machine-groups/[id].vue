<script setup lang="ts">
import { enumLabel } from '~/utils/enumLabels'
import { useAppI18n } from '~/composables/useAppI18n'
import { machinePath } from '~/utils/entityLinks'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import {
  FolderTree, ArrowLeft, Settings2, Grid3x3, Cpu, Clock, AlertTriangle, Crown, UsersRound, Plus, X, Ticket, UserSearch
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import GroupingViewNav from '~/components/groups/GroupingViewNav.vue'
import GroupHealthBar from '~/components/groups/GroupHealthBar.vue'
import StationCoverageLookup from '~/components/groups/StationCoverageLookup.vue'
import { useGroupingViews, errorText } from '~/composables/useGroupingViews'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { disciplineName } from '~/utils/dedicationMatrix'
import type { GroupRollup } from '~/utils/groupRollup'
import type { DedicationCell, DedicationMatrixPersonnelGroup, DedicationMatrixTechnician, DedicationTargetType } from '~/types/groups'
import { ticketTitleText } from '~/utils/ticketGeneratedText'
import { assigneeName } from '~/utils/ticketAssignee'

definePageMeta({ layout: 'shadcn-dashboard' })

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

interface DetailMachine {
  id: string
  name?: string
  customIdentifier?: string
  machineType?: string | null
  status?: string | null
  isDirectMember: boolean
  openTickets: number
}
interface DetailTicket { id: string; ticketNumber?: string; title?: string; status?: string; priority?: string; stationName?: string; isLineStop?: boolean; slaDueAt?: string; assignedTechnicianName?: string }
interface Detail {
  group: { id: string; name: string; description?: string | null; groupType?: string | null; leadEngineerName?: string | null; organizationId?: string | null }
  rollup: GroupRollup
  path: Array<{ id: string; name: string }>
  children: Array<{ id: string; name: string; groupType?: string | null; rollup?: GroupRollup }>
  machines: DetailMachine[]
  openTickets: DetailTicket[]
  ticketsAvailable: boolean
  dedications: { personnelGroups: DedicationMatrixPersonnelGroup[]; technicians: DedicationMatrixTechnician[]; cells: DedicationCell[] } | null
}

const route = useRoute()
const groupId = computed(() => String(route.params.id))
const views = useGroupingViews()
const { canManage } = views

const detail = ref<Detail | null>(null)
const notFound = ref(false)
const error = ref<string | null>(null)
const { showSkeleton, track } = useInitialLoad(() => !!detail.value)
usePageBreadcrumb(() => detail.value?.group.name ?? '', { title: () => (detail.value ? t('groups.detail.tabTitle', { name: detail.value.group.name }) : t('groups.page.title')) })

async function load() {
  try {
    detail.value = await $fetch<Detail>(`/api/machine-groups/${encodeURIComponent(groupId.value)}/overview`)
    notFound.value = false
    error.value = null
  } catch (caught) {
    const status = (caught as any)?.statusCode ?? (caught as any)?.response?.status
    if (status === 404) notFound.value = true
    else error.value = errorText(caught, t('groups.detail.loadFailed'))
  }
}
onMounted(() => { track(load()) })
watch(groupId, () => { detail.value = null; track(load()) })

const teams = computed(() => (detail.value?.dedications?.cells ?? []).filter(c => c.targetType === 'group'))
const people = computed(() => (detail.value?.dedications?.cells ?? []).filter(c => c.targetType === 'person'))
const teamById = computed(() => new Map((detail.value?.dedications?.personnelGroups ?? []).map(g => [g.id, g])))

const newTeamId = ref('')
const teamOptions = computed(() => {
  const direct = new Set(teams.value.filter(c => c.isDirect).map(c => c.targetId))
  return (detail.value?.dedications?.personnelGroups ?? []).filter(g => !direct.has(g.id))
})
async function addTeam() {
  const team = teamById.value.get(newTeamId.value)
  if (!team) return
  if (await views.dedicate(groupId.value, 'group', team.id, team.name)) {
    newTeamId.value = ''
    await load()
  }
}
async function removeDedication(targetType: DedicationTargetType, targetId: string) {
  if (await views.undedicate(groupId.value, targetType, targetId)) await load()
}

const stationFilter = ref<'all' | 'tickets' | 'direct'>('all')
const machines = computed(() => {
  const list = detail.value?.machines ?? []
  const filtered = stationFilter.value === 'tickets' ? list.filter(m => m.openTickets > 0)
    : stationFilter.value === 'direct' ? list.filter(m => m.isDirectMember) : list
  return [...filtered].sort((a, b) => b.openTickets - a.openTickets || (a.customIdentifier || a.name || '').localeCompare(b.customIdentifier || b.name || ''))
})
const coverageStation = ref<string | null>(null)
const coverageKey = ref(0)
function whoCovers(machineId: string) {
  coverageStation.value = machineId
  coverageKey.value++
  if (typeof document !== 'undefined') requestAnimationFrame(() => document.getElementById('coverage-heading')?.scrollIntoView({ behavior: 'smooth', block: 'center' }))
}

const statusTone = (status?: string | null) => {
  const s = (status || 'active').toLowerCase()
  if (s === 'active') return 'text-emerald-600 dark:text-emerald-400'
  if (s === 'maintenance') return 'text-amber-600 dark:text-amber-400'
  return 'text-muted-foreground'
}
const isOverdue = (ticket: DetailTicket) => !!ticket.slaDueAt && new Date(ticket.slaDueAt).getTime() < Date.now()
const disciplineLabel = (value: number | string | null | undefined) => tEnum('groups.discipline', disciplineName(value))
/** Where a dedication comes from ("Direct · Recipe Night shift"), the words in the current language. */
function sourceLabel(cell: DedicationCell): string {
  const what = cell.source === 'group_lead' ? t('groups.words.groupLead') : (cell.recipeName ? t('groups.detail.recipeNamed', { name: cell.recipeName }) : t('groups.detail.recipe'))
  return cell.isDirect ? t('groups.detail.sourceDirect', { what }) : t('groups.detail.sourceInherited', { group: cell.sourceMachineGroupName, what })
}
const stationFilterOptions = computed(() => [
  { value: 'all', label: t('groups.detail.subtree') },
  { value: 'direct', label: t('groups.words.direct') },
  { value: 'tickets', label: t('groups.words.openTickets') }
])
const machineLabel = (m: DetailMachine) => m.customIdentifier && m.name && m.customIdentifier !== m.name ? `${m.customIdentifier} - ${m.name}` : (m.customIdentifier || m.name || m.id)
</script>

<template>
  <div class="space-y-6 pb-12">
    <div class="flex flex-col lg:flex-row lg:items-end justify-between gap-4 border-b border-border pb-5">
      <div class="min-w-0">
        <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
          <FolderTree class="h-6 w-6 shrink-0 text-muted-foreground" />
          <span class="truncate" data-testid="machine-group-title">{{ detail?.group.name ?? t('groups.detail.title') }}</span>
        </h1>
        <div v-if="detail" class="flex flex-wrap items-center gap-2 mt-2 text-xs text-muted-foreground">
          <Badge v-if="detail.group.groupType" variant="outline">{{ tEnum('groups.type', detail.group.groupType) }}</Badge>
          <span v-if="detail.path?.length" data-testid="machine-group-path">
            {{ t('groups.detail.in') }}
            <template v-for="(a, i) in detail.path" :key="a.id">
              <span v-if="i" class="text-muted-foreground/60"> / </span>
              <NuxtLink :to="`/dashboard/machine-groups/${a.id}`" class="text-foreground hover:underline">{{ a.name }}</NuxtLink>
            </template>
          </span>
          <span v-if="detail.group.leadEngineerName" class="inline-flex items-center gap-1 text-amber-700 dark:text-amber-400"><Crown class="size-3.5" />{{ t('groups.detail.lead', { name: detail.group.leadEngineerName }) }}</span>
          <span>{{ detail.group.organizationId ? t('groups.detail.organisationGroup') : t('groups.words.platformManaged') }}</span>
          <span v-if="detail.group.description">· {{ detail.group.description }}</span>
        </div>
        <GroupingViewNav current="machine-groups" class="mt-3" />
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <NuxtLink to="/dashboard/machine-groups"><Button variant="outline" size="sm" class="rounded-lg text-xs"><ArrowLeft class="w-3.5 h-3.5 mr-1.5" />{{ t('groups.detail.allGroups') }}</Button></NuxtLink>
        <NuxtLink to="/dashboard/dedications"><Button variant="outline" size="sm" class="rounded-lg text-xs"><Grid3x3 class="w-3.5 h-3.5 mr-1.5" />{{ t('groups.detail.dedicationsBoard') }}</Button></NuxtLink>
        <NuxtLink :to="{ path: '/dashboard/machine-groups', query: { tab: 'manage' } }"><Button variant="outline" size="sm" class="rounded-lg text-xs"><Settings2 class="w-3.5 h-3.5 mr-1.5" />{{ t('groups.detail.editStructure') }}</Button></NuxtLink>
      </div>
    </div>

    <template v-if="showSkeleton">
      <SkeletonStatTiles />
      <SkeletonPanes layout="detail" />
    </template>
    <div v-else-if="notFound" class="rounded-lg border border-dashed border-border p-10 text-center text-sm text-muted-foreground">{{ t('groups.detail.notFound') }}</div>
    <div v-else-if="error && !detail" class="rounded-lg border border-destructive/40 bg-destructive/5 p-4 text-sm text-destructive">{{ error }}</div>
    <template v-else-if="detail">
      <div class="grid grid-cols-2 lg:grid-cols-4 gap-3">
        <div class="rounded-lg border border-border bg-card p-3 space-y-2">
          <div class="text-xs text-muted-foreground flex items-center gap-1"><Cpu class="size-3.5" />{{ t('groups.words.stations') }}</div>
          <div class="text-xl font-bold tabular-nums">{{ detail.rollup.machineIds.length }}</div>
          <GroupHealthBar v-if="detail.rollup.machineIds.length" :health="detail.rollup.health" />
        </div>
        <div class="rounded-lg border border-border bg-card p-3">
          <div class="text-xs text-muted-foreground flex items-center gap-1"><Ticket class="size-3.5" />{{ t('groups.words.openTickets') }}</div>
          <div class="text-xl font-bold tabular-nums">{{ detail.ticketsAvailable ? detail.rollup.openTickets : t('groups.words.notAvailable') }}</div>
        </div>
        <div class="rounded-lg border border-border bg-card p-3">
          <div class="text-xs text-muted-foreground flex items-center gap-1"><Clock class="size-3.5" />{{ t('groups.words.slaOverdue') }}</div>
          <div class="text-xl font-bold tabular-nums" :class="detail.rollup.overdueTickets ? 'text-rose-600 dark:text-rose-400' : ''">{{ detail.rollup.overdueTickets }}</div>
        </div>
        <div class="rounded-lg border border-border bg-card p-3">
          <div class="text-xs text-muted-foreground flex items-center gap-1"><AlertTriangle class="size-3.5" />{{ t('groups.detail.criticalLineStops') }}</div>
          <div class="text-xl font-bold tabular-nums" :class="detail.rollup.criticalTickets || detail.rollup.lineStops ? 'text-rose-600 dark:text-rose-400' : ''">{{ detail.rollup.criticalTickets }} · {{ detail.rollup.lineStops }}</div>
        </div>
      </div>

      <div class="grid grid-cols-1 xl:grid-cols-5 gap-4">
        <div class="xl:col-span-3 space-y-4">
          <section v-if="detail.children.length" class="space-y-2" aria-labelledby="children-heading">
            <h2 id="children-heading" class="text-sm font-semibold">{{ t('groups.detail.subGroups') }}</h2>
            <div class="grid grid-cols-1 md:grid-cols-2 gap-2">
              <NuxtLink
                v-for="c in detail.children"
                :key="c.id"
                v-ctx="{ entityType: 'general', kindLabel: t('groups.words.machineGroup'), entityId: c.id, entityName: c.name, link: `/dashboard/machine-groups/${c.id}` }"
                :to="`/dashboard/machine-groups/${c.id}`"
                class="rounded-lg border border-border bg-card p-3 space-y-1.5 hover:border-primary/40"
                data-testid="child-group"
              >
                <div class="flex items-center gap-2">
                  <span class="font-medium truncate flex-1">{{ c.name }}</span>
                  <Badge v-if="c.groupType" variant="outline" class="text-2xs">{{ tEnum('groups.type', c.groupType) }}</Badge>
                </div>
                <div v-if="c.rollup" class="text-xs text-muted-foreground">
                  {{ t('groups.detail.childSummary', { stations: c.rollup.machineIds.length, open: c.rollup.openTickets }) }}
                  <span v-if="c.rollup.overdueTickets" class="text-rose-600 dark:text-rose-400"> {{ t('groups.detail.childOverdue', { count: c.rollup.overdueTickets }) }}</span>
                </div>
                <GroupHealthBar v-if="c.rollup && c.rollup.machineIds.length" :health="c.rollup.health" />
              </NuxtLink>
            </div>
          </section>

          <section class="rounded-lg border border-border bg-card" aria-labelledby="stations-heading">
            <header class="flex items-center justify-between gap-2 px-4 py-3 border-b border-border">
              <h2 id="stations-heading" class="text-sm font-semibold flex items-center gap-2"><Cpu class="size-4" />{{ t('groups.words.stations') }}</h2>
              <SegmentedControl
                v-model="stationFilter"
                :options="stationFilterOptions"
                size="sm"
                :aria-label="t('groups.detail.stationFilter')"
              />
            </header>
            <ul v-if="machines.length" class="divide-y divide-border max-h-[32rem] overflow-auto">
              <li
                v-for="m in machines"
                :key="m.id"
                v-ctx="{ entityType: 'machine', entityId: m.id, entityName: m.name, machineId: m.id, machineName: m.customIdentifier || m.name }"
                class="flex items-center gap-3 px-4 py-2 hover:bg-muted/30"
                data-testid="station-row"
              >
                <div class="min-w-0 flex-1">
                  <NuxtLink :to="machinePath(m.id)" class="text-sm font-medium hover:underline truncate block">{{ machineLabel(m) }}</NuxtLink>
                  <div class="text-xs text-muted-foreground">
                    <span :class="statusTone(m.status)">{{ tEnum('groups.stationStatus', (m.status || 'active').toLowerCase()) }}</span>
                    <span v-if="m.machineType"> · {{ enumLabel(m.machineType) }}</span>
                    <span v-if="!m.isDirectMember"> {{ t('groups.detail.inSubGroup') }}</span>
                  </div>
                </div>
                <NuxtLink v-if="m.openTickets" :to="{ path: '/dashboard/tickets', query: { stationId: m.id } }">
                  <Badge variant="destructive" class="text-2xs">{{ t('groups.detail.openCount', { count: m.openTickets }) }}</Badge>
                </NuxtLink>
                <Button variant="ghost" size="sm" class="h-7 text-xs" :aria-label="t('groups.detail.whoCoversLabel', { station: machineLabel(m) })" @click="whoCovers(m.id)">
                  <UserSearch class="size-3.5 mr-1" />{{ t('groups.detail.whoCovers') }}
                </Button>
              </li>
            </ul>
            <p v-else class="p-6 text-center text-sm text-muted-foreground">{{ t('groups.detail.noStation') }}</p>
          </section>
        </div>

        <div class="xl:col-span-2 space-y-4">
          <section class="rounded-lg border border-border bg-card" aria-labelledby="dedicated-heading">
            <header class="px-4 py-3 border-b border-border">
              <h2 id="dedicated-heading" class="text-sm font-semibold flex items-center gap-2"><UsersRound class="size-4" />{{ t('groups.detail.dedicatedHeading') }}</h2>
            </header>
            <p v-if="!detail.dedications" class="p-4 text-sm text-muted-foreground">{{ t('groups.detail.dedicationsUnavailable') }}</p>
            <template v-else>
              <div v-if="canManage" class="flex gap-2 p-3 border-b border-border bg-muted/20">
                <SearchableSelect
                  v-model="newTeamId"
                  :options="teamOptions.map(team => ({ id: team.id, label: team.name, sublabel: disciplineLabel(team.discipline) }))"
                  :placeholder="t('groups.detail.dedicateTeam')"
                  clearable
                  empty-value=""
                  size="sm"
                  class="flex-1"
                  :aria-label="t('groups.detail.teamToDedicate')"
                  data-testid="team-picker"
                />
                <Button size="sm" :disabled="!newTeamId || views.busy.value" @click="addTeam"><Plus class="size-3.5 mr-1" />{{ t('groups.detail.add') }}</Button>
              </div>
              <ul v-if="teams.length || people.length" class="divide-y divide-border">
                <li v-for="c in [...teams, ...people]" :key="`${c.targetType}-${c.targetId}`" class="flex items-start gap-2 px-4 py-2.5" data-testid="dedication-row">
                  <component :is="c.targetType === 'group' ? UsersRound : (c.source === 'group_lead' ? Crown : UserSearch)" class="size-4 mt-0.5 text-muted-foreground shrink-0" />
                  <div class="min-w-0 flex-1">
                    <NuxtLink v-if="c.targetType === 'group'" :to="`/dashboard/personnel-groups/${c.targetId}`" class="text-sm font-medium hover:underline">{{ c.targetName }}</NuxtLink>
                    <NuxtLink v-else :to="`/dashboard/users/${encodeURIComponent(c.targetId)}`" class="text-sm font-medium hover:underline">{{ c.targetName }}</NuxtLink>
                    <div class="text-xs text-muted-foreground">{{ sourceLabel(c) }}</div>
                    <div v-if="c.targetType === 'group' && teamById.get(c.targetId)" class="text-2xs text-muted-foreground">
                      {{ disciplineLabel(teamById.get(c.targetId)!.discipline) }} · {{ t('groups.words.members', { count: teamById.get(c.targetId)!.memberUserIds.length }) }}
                    </div>
                  </div>
                  <Badge :variant="c.isDirect ? 'default' : 'outline'" class="text-2xs shrink-0">{{ c.isDirect ? t('groups.words.direct') : t('groups.words.inherited') }}</Badge>
                  <Button
                    v-if="canManage && c.isDirect && c.source !== 'group_lead'"
                    variant="ghost" size="icon" class="size-7 shrink-0"
                    :aria-label="t('groups.detail.removeDedication', { name: c.targetName })"
                    @click="removeDedication(c.targetType, c.targetId)"
                  ><X class="size-3.5" /></Button>
                </li>
              </ul>
              <p v-else class="p-4 text-sm text-muted-foreground">{{ t('groups.detail.nobodyDedicated') }}</p>
            </template>
          </section>

          <section class="rounded-lg border border-border bg-card" aria-labelledby="tickets-heading">
            <header class="flex items-center justify-between px-4 py-3 border-b border-border">
              <h2 id="tickets-heading" class="text-sm font-semibold flex items-center gap-2"><Ticket class="size-4" />{{ t('groups.words.openTickets') }}</h2>
              <span class="text-xs text-muted-foreground tabular-nums">{{ detail.openTickets.length }}</span>
            </header>
            <p v-if="!detail.ticketsAvailable" class="p-4 text-sm text-muted-foreground">{{ t('groups.detail.ticketsUnavailable') }}</p>
            <ul v-else-if="detail.openTickets.length" class="divide-y divide-border max-h-80 overflow-auto">
              <li v-for="ticket in detail.openTickets" :key="ticket.id" v-ctx:ticket="ticket" class="px-4 py-2 space-y-0.5">
                <div class="flex items-center gap-2">
                  <NuxtLink :to="`/dashboard/tickets/${ticket.ticketNumber || ticket.id}`" class="text-sm font-medium hover:underline truncate flex-1">{{ ticket.ticketNumber ? `${ticket.ticketNumber} · ` : '' }}{{ ticketTitleText(ticket) }}</NuxtLink>
                  <Badge :variant="ticket.priority === 'Critical' ? 'destructive' : 'outline'" class="text-2xs">{{ tEnum('tickets.priority', ticket.priority) }}</Badge>
                </div>
                <div class="text-xs text-muted-foreground">
                  {{ ticket.stationName || t('groups.detail.groupTicket') }} · {{ tEnum('tickets.status', ticket.status) }}<span v-if="assigneeName(ticket.assignedTechnicianName)"> · {{ assigneeName(ticket.assignedTechnicianName) }}</span>
                  <span v-if="ticket.isLineStop" class="text-rose-600 dark:text-rose-400"> {{ t('groups.detail.lineStop') }}</span>
                  <span v-if="isOverdue(ticket)" class="text-rose-600 dark:text-rose-400"> {{ t('groups.detail.slaOverdue') }}</span>
                </div>
              </li>
            </ul>
            <p v-else class="p-4 text-sm text-muted-foreground">{{ t('groups.detail.noOpenTickets') }}</p>
          </section>
        </div>
      </div>

      <StationCoverageLookup :key="coverageKey" :initial-machine-id="coverageStation" />
    </template>
  </div>
</template>
