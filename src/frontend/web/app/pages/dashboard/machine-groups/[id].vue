<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import {
  FolderTree, ArrowLeft, Settings2, Grid3x3, Cpu, Clock, AlertTriangle, Crown, UsersRound, Plus, X, Ticket, UserSearch
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { NativeSelect, NativeSelectOption } from '~/components/ui/native-select'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import GroupingViewNav from '~/components/groups/GroupingViewNav.vue'
import GroupHealthBar from '~/components/groups/GroupHealthBar.vue'
import StationCoverageLookup from '~/components/groups/StationCoverageLookup.vue'
import { useGroupingViews, errorText } from '~/composables/useGroupingViews'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { cellSourceLabel, disciplineName } from '~/utils/dedicationMatrix'
import type { GroupRollup } from '~/utils/groupRollup'
import type { DedicationCell, DedicationMatrixPersonnelGroup, DedicationMatrixTechnician, DedicationTargetType } from '~/types/groups'

definePageMeta({ layout: 'shadcn-dashboard' })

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

async function load() {
  try {
    detail.value = await $fetch<Detail>(`/api/machine-groups/${encodeURIComponent(groupId.value)}/overview`)
    notFound.value = false
    error.value = null
  } catch (caught) {
    const status = (caught as any)?.statusCode ?? (caught as any)?.response?.status
    if (status === 404) notFound.value = true
    else error.value = errorText(caught, 'Could not load the machine group')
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
const isOverdue = (t: DetailTicket) => !!t.slaDueAt && new Date(t.slaDueAt).getTime() < Date.now()
const machineLabel = (m: DetailMachine) => m.customIdentifier && m.name && m.customIdentifier !== m.name ? `${m.customIdentifier} - ${m.name}` : (m.customIdentifier || m.name || m.id)
</script>

<template>
  <div class="space-y-6 pb-12">
    <div class="flex flex-col lg:flex-row lg:items-end justify-between gap-4 border-b border-border pb-5">
      <div class="min-w-0">
        <div class="flex flex-wrap items-center gap-2 text-xs font-bold uppercase tracking-wider text-primary mb-1">
          <NuxtLink to="/dashboard" class="hover:underline">Dashboard</NuxtLink>
          <span class="text-muted-foreground/50">/</span>
          <NuxtLink to="/dashboard/machine-groups" class="hover:underline">Machine Groups</NuxtLink>
          <template v-for="a in detail?.path ?? []" :key="a.id">
            <span class="text-muted-foreground/50">/</span>
            <NuxtLink :to="`/dashboard/machine-groups/${a.id}`" class="hover:underline">{{ a.name }}</NuxtLink>
          </template>
          <span class="text-muted-foreground/50">/</span>
          <span class="text-muted-foreground">{{ detail?.group.name ?? '…' }}</span>
        </div>
        <h1 class="text-2xl font-black tracking-tight text-foreground flex items-center gap-3">
          <div class="p-2 rounded-xl bg-primary/10 text-primary border border-primary/20"><FolderTree class="h-6 w-6" /></div>
          <span class="truncate" data-testid="machine-group-title">{{ detail?.group.name ?? 'Machine group' }}</span>
        </h1>
        <div v-if="detail" class="flex flex-wrap items-center gap-2 mt-2 text-xs text-muted-foreground">
          <Badge v-if="detail.group.groupType" variant="outline">{{ detail.group.groupType }}</Badge>
          <span v-if="detail.group.leadEngineerName" class="inline-flex items-center gap-1 text-amber-700 dark:text-amber-400"><Crown class="size-3.5" />Lead {{ detail.group.leadEngineerName }}</span>
          <span>{{ detail.group.organizationId ? 'Organisation group' : 'Platform-managed' }}</span>
          <span v-if="detail.group.description">· {{ detail.group.description }}</span>
        </div>
        <GroupingViewNav current="machine-groups" class="mt-3" />
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <NuxtLink to="/dashboard/machine-groups"><Button variant="outline" size="sm" class="rounded-xl text-xs"><ArrowLeft class="w-3.5 h-3.5 mr-1.5" />All groups</Button></NuxtLink>
        <NuxtLink to="/dashboard/dedications"><Button variant="outline" size="sm" class="rounded-xl text-xs"><Grid3x3 class="w-3.5 h-3.5 mr-1.5" />Dedications board</Button></NuxtLink>
        <NuxtLink :to="{ path: '/dashboard/machine-groups', query: { tab: 'manage' } }"><Button variant="outline" size="sm" class="rounded-xl text-xs"><Settings2 class="w-3.5 h-3.5 mr-1.5" />Edit structure</Button></NuxtLink>
      </div>
    </div>

    <template v-if="showSkeleton">
      <SkeletonStatTiles />
      <SkeletonPanes layout="detail" />
    </template>
    <div v-else-if="notFound" class="rounded-xl border border-dashed border-border p-10 text-center text-sm text-muted-foreground">This machine group does not exist.</div>
    <div v-else-if="error && !detail" class="rounded-xl border border-destructive/40 bg-destructive/5 p-4 text-sm text-destructive">{{ error }}</div>
    <template v-else-if="detail">
      <div class="grid grid-cols-2 lg:grid-cols-4 gap-3">
        <div class="rounded-xl border border-border bg-card p-3 space-y-2">
          <div class="text-xs text-muted-foreground flex items-center gap-1"><Cpu class="size-3.5" />Stations</div>
          <div class="text-xl font-bold tabular-nums">{{ detail.rollup.machineIds.length }}</div>
          <GroupHealthBar v-if="detail.rollup.machineIds.length" :health="detail.rollup.health" />
        </div>
        <div class="rounded-xl border border-border bg-card p-3">
          <div class="text-xs text-muted-foreground flex items-center gap-1"><Ticket class="size-3.5" />Open tickets</div>
          <div class="text-xl font-bold tabular-nums">{{ detail.ticketsAvailable ? detail.rollup.openTickets : 'n/a' }}</div>
        </div>
        <div class="rounded-xl border border-border bg-card p-3">
          <div class="text-xs text-muted-foreground flex items-center gap-1"><Clock class="size-3.5" />SLA overdue</div>
          <div class="text-xl font-bold tabular-nums" :class="detail.rollup.overdueTickets ? 'text-rose-600 dark:text-rose-400' : ''">{{ detail.rollup.overdueTickets }}</div>
        </div>
        <div class="rounded-xl border border-border bg-card p-3">
          <div class="text-xs text-muted-foreground flex items-center gap-1"><AlertTriangle class="size-3.5" />Critical · line stops</div>
          <div class="text-xl font-bold tabular-nums" :class="detail.rollup.criticalTickets || detail.rollup.lineStops ? 'text-rose-600 dark:text-rose-400' : ''">{{ detail.rollup.criticalTickets }} · {{ detail.rollup.lineStops }}</div>
        </div>
      </div>

      <div class="grid grid-cols-1 xl:grid-cols-5 gap-4">
        <div class="xl:col-span-3 space-y-4">
          <section v-if="detail.children.length" class="space-y-2" aria-labelledby="children-heading">
            <h2 id="children-heading" class="text-sm font-semibold">Sub-groups</h2>
            <div class="grid grid-cols-1 md:grid-cols-2 gap-2">
              <NuxtLink
                v-for="c in detail.children"
                :key="c.id"
                v-ctx="{ entityType: 'general', kindLabel: 'Machine group', entityId: c.id, entityName: c.name, link: `/dashboard/machine-groups/${c.id}` }"
                :to="`/dashboard/machine-groups/${c.id}`"
                class="rounded-xl border border-border bg-card p-3 space-y-1.5 hover:border-primary/40"
                data-testid="child-group"
              >
                <div class="flex items-center gap-2">
                  <span class="font-medium truncate flex-1">{{ c.name }}</span>
                  <Badge v-if="c.groupType" variant="outline" class="text-[10px]">{{ c.groupType }}</Badge>
                </div>
                <div v-if="c.rollup" class="text-xs text-muted-foreground">
                  {{ c.rollup.machineIds.length }} stations · {{ c.rollup.openTickets }} open
                  <span v-if="c.rollup.overdueTickets" class="text-rose-600 dark:text-rose-400"> · {{ c.rollup.overdueTickets }} overdue</span>
                </div>
                <GroupHealthBar v-if="c.rollup && c.rollup.machineIds.length" :health="c.rollup.health" />
              </NuxtLink>
            </div>
          </section>

          <section class="rounded-xl border border-border bg-card" aria-labelledby="stations-heading">
            <header class="flex items-center justify-between gap-2 px-4 py-3 border-b border-border">
              <h2 id="stations-heading" class="text-sm font-semibold flex items-center gap-2"><Cpu class="size-4" />Stations</h2>
              <NativeSelect v-model="stationFilter" class="h-8 text-xs" aria-label="Station filter">
                <NativeSelectOption value="all">All in subtree</NativeSelectOption>
                <NativeSelectOption value="direct">Direct members</NativeSelectOption>
                <NativeSelectOption value="tickets">With open tickets</NativeSelectOption>
              </NativeSelect>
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
                  <NuxtLink :to="{ path: '/dashboard/machines', query: { id: m.id } }" class="text-sm font-medium hover:underline truncate block">{{ machineLabel(m) }}</NuxtLink>
                  <div class="text-xs text-muted-foreground">
                    <span :class="statusTone(m.status)">{{ m.status || 'active' }}</span>
                    <span v-if="m.machineType"> · {{ m.machineType }}</span>
                    <span v-if="!m.isDirectMember"> · in a sub-group</span>
                  </div>
                </div>
                <NuxtLink v-if="m.openTickets" :to="{ path: '/dashboard/tickets', query: { stationId: m.id } }">
                  <Badge variant="destructive" class="text-[10px]">{{ m.openTickets }} open</Badge>
                </NuxtLink>
                <Button variant="ghost" size="sm" class="h-7 text-xs" :aria-label="`Who covers ${machineLabel(m)}`" @click="whoCovers(m.id)">
                  <UserSearch class="size-3.5 mr-1" />Who covers
                </Button>
              </li>
            </ul>
            <p v-else class="p-6 text-center text-sm text-muted-foreground">No station in this group.</p>
          </section>
        </div>

        <div class="xl:col-span-2 space-y-4">
          <section class="rounded-xl border border-border bg-card" aria-labelledby="dedicated-heading">
            <header class="px-4 py-3 border-b border-border">
              <h2 id="dedicated-heading" class="text-sm font-semibold flex items-center gap-2"><UsersRound class="size-4" />Dedicated teams & technicians</h2>
            </header>
            <p v-if="!detail.dedications" class="p-4 text-sm text-muted-foreground">Dedications are unavailable.</p>
            <template v-else>
              <div v-if="canManage" class="flex gap-2 p-3 border-b border-border bg-muted/20">
                <NativeSelect v-model="newTeamId" class="flex-1 w-full" aria-label="Team to dedicate" data-testid="team-picker">
                  <NativeSelectOption value="">Dedicate a team…</NativeSelectOption>
                  <NativeSelectOption v-for="t in teamOptions" :key="t.id" :value="t.id">{{ t.name }} ({{ disciplineName(t.discipline) }})</NativeSelectOption>
                </NativeSelect>
                <Button size="sm" :disabled="!newTeamId || views.busy.value" @click="addTeam"><Plus class="size-3.5 mr-1" />Add</Button>
              </div>
              <ul v-if="teams.length || people.length" class="divide-y divide-border">
                <li v-for="c in [...teams, ...people]" :key="`${c.targetType}-${c.targetId}`" class="flex items-start gap-2 px-4 py-2.5" data-testid="dedication-row">
                  <component :is="c.targetType === 'group' ? UsersRound : (c.source === 'group_lead' ? Crown : UserSearch)" class="size-4 mt-0.5 text-muted-foreground shrink-0" />
                  <div class="min-w-0 flex-1">
                    <NuxtLink v-if="c.targetType === 'group'" :to="`/dashboard/personnel-groups/${c.targetId}`" class="text-sm font-medium hover:underline">{{ c.targetName }}</NuxtLink>
                    <NuxtLink v-else :to="`/dashboard/users/${encodeURIComponent(c.targetId)}`" class="text-sm font-medium hover:underline">{{ c.targetName }}</NuxtLink>
                    <div class="text-xs text-muted-foreground">{{ cellSourceLabel(c) }}</div>
                    <div v-if="c.targetType === 'group' && teamById.get(c.targetId)" class="text-[11px] text-muted-foreground">
                      {{ disciplineName(teamById.get(c.targetId)!.discipline) }} · {{ teamById.get(c.targetId)!.memberUserIds.length }} members
                    </div>
                  </div>
                  <Badge :variant="c.isDirect ? 'default' : 'outline'" class="text-[10px] shrink-0">{{ c.isDirect ? 'Direct' : 'Inherited' }}</Badge>
                  <Button
                    v-if="canManage && c.isDirect && c.source !== 'group_lead'"
                    variant="ghost" size="icon" class="size-7 shrink-0"
                    :aria-label="`Remove dedication of ${c.targetName}`"
                    @click="removeDedication(c.targetType, c.targetId)"
                  ><X class="size-3.5" /></Button>
                </li>
              </ul>
              <p v-else class="p-4 text-sm text-muted-foreground">Nobody is dedicated to this group or its parents.</p>
            </template>
          </section>

          <section class="rounded-xl border border-border bg-card" aria-labelledby="tickets-heading">
            <header class="flex items-center justify-between px-4 py-3 border-b border-border">
              <h2 id="tickets-heading" class="text-sm font-semibold flex items-center gap-2"><Ticket class="size-4" />Open tickets</h2>
              <span class="text-xs text-muted-foreground tabular-nums">{{ detail.openTickets.length }}</span>
            </header>
            <p v-if="!detail.ticketsAvailable" class="p-4 text-sm text-muted-foreground">Tickets are unavailable.</p>
            <ul v-else-if="detail.openTickets.length" class="divide-y divide-border max-h-80 overflow-auto">
              <li v-for="t in detail.openTickets" :key="t.id" v-ctx:ticket="t" class="px-4 py-2 space-y-0.5">
                <div class="flex items-center gap-2">
                  <NuxtLink :to="`/dashboard/tickets/${t.ticketNumber || t.id}`" class="text-sm font-medium hover:underline truncate flex-1">{{ t.ticketNumber ? `${t.ticketNumber} · ` : '' }}{{ t.title }}</NuxtLink>
                  <Badge :variant="t.priority === 'Critical' ? 'destructive' : 'outline'" class="text-[10px]">{{ t.priority }}</Badge>
                </div>
                <div class="text-xs text-muted-foreground">
                  {{ t.stationName || 'Group ticket' }} · {{ t.status }}<span v-if="t.assignedTechnicianName"> · {{ t.assignedTechnicianName }}</span>
                  <span v-if="t.isLineStop" class="text-rose-600 dark:text-rose-400"> · line stop</span>
                  <span v-if="isOverdue(t)" class="text-rose-600 dark:text-rose-400"> · SLA overdue</span>
                </div>
              </li>
            </ul>
            <p v-else class="p-4 text-sm text-muted-foreground">No open tickets.</p>
          </section>
        </div>
      </div>

      <StationCoverageLookup :key="coverageKey" :initial-machine-id="coverageStation" />
    </template>
  </div>
</template>
