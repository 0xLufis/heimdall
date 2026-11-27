<script setup lang="ts">
import { computed } from 'vue'
import { ChevronRight, ChevronDown, Cpu, AlertTriangle, Clock, Crown, UsersRound } from 'lucide-vue-next'
import { Badge } from '~/components/ui/badge'
import GroupHealthBar from '~/components/groups/GroupHealthBar.vue'
import { listItemContext } from '~/utils/contextMenuActions'
import type { GroupRollup } from '~/utils/groupRollup'
import type { DedicationCell } from '~/types/groups'
import { useAppI18n } from '~/composables/useAppI18n'

defineOptions({ name: 'MachineGroupOverviewNode' })

interface NodeGroup { id: string; name: string; groupType?: string | null; leadEngineerName?: string | null; description?: string | null }

/** One machine group in the overview tree: a card with its roll-up and dedications, then its sub-groups. */
const props = defineProps<{
  group: NodeGroup
  depth: number
  childrenOf: (id: string) => NodeGroup[]
  rollups: Record<string, GroupRollup>
  cellsOf: (id: string) => DedicationCell[]
  expanded: Set<string>
  visible: (id: string) => boolean
}>()
const emit = defineEmits<{ (e: 'toggle', id: string): void; (e: 'manage', id: string): void }>()

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const children = computed(() => props.childrenOf(props.group.id).filter(c => props.visible(c.id)))
const rollup = computed(() => props.rollups[props.group.id])
const isOpen = computed(() => props.expanded.has(props.group.id))
const teams = computed(() => props.cellsOf(props.group.id).filter(c => c.targetType === 'group'))
const people = computed(() => props.cellsOf(props.group.id).filter(c => c.targetType === 'person'))

const context = computed(() => ({
  ...listItemContext(t('groups.words.machineGroup'), { id: props.group.id, name: props.group.name }, [
    { id: 'manage', label: t('groups.overview.editGroup'), icon: 'edit' as const, run: () => emit('manage', props.group.id) }
  ]),
  link: `/dashboard/machine-groups/${props.group.id}`
}))
</script>

<template>
  <li class="space-y-2" data-testid="overview-node">
    <div v-ctx="context" class="rounded-lg border border-border bg-card p-3 hover:border-primary/40 transition-colors">
      <div class="flex items-start gap-2">
        <button
          v-if="childrenOf(group.id).length"
          type="button"
          class="mt-0.5 size-6 inline-flex shrink-0 items-center justify-center rounded hover:bg-muted"
          :aria-label="isOpen ? t('groups.overview.collapse', { name: group.name }) : t('groups.overview.expand', { name: group.name })"
          :aria-expanded="isOpen"
          @click="emit('toggle', group.id)"
        >
          <ChevronDown v-if="isOpen" class="size-4" />
          <ChevronRight v-else class="size-4" />
        </button>
        <span v-else class="size-6 shrink-0" />
        <div class="min-w-0 flex-1 space-y-2">
          <div class="flex flex-wrap items-center gap-2">
            <NuxtLink :to="`/dashboard/machine-groups/${group.id}`" class="font-semibold text-foreground hover:underline truncate">{{ group.name }}</NuxtLink>
            <Badge v-if="group.groupType" variant="outline" class="text-2xs">{{ tEnum('groups.type', group.groupType) }}</Badge>
            <span v-if="group.leadEngineerName" class="inline-flex items-center gap-1 text-2xs text-amber-700 dark:text-amber-400"><Crown class="size-3" />{{ group.leadEngineerName }}</span>
            <span v-if="childrenOf(group.id).length" class="text-2xs text-muted-foreground">{{ t('groups.words.subGroups', { count: childrenOf(group.id).length }) }}</span>
          </div>
          <div v-if="rollup" class="grid grid-cols-2 sm:grid-cols-4 gap-2 text-xs">
            <span class="inline-flex items-center gap-1 text-muted-foreground"><Cpu class="size-3.5" /><b class="text-foreground tabular-nums">{{ rollup.machineIds.length }}</b> {{ t('groups.overview.nodeStations') }}</span>
            <span class="inline-flex items-center gap-1 text-muted-foreground"><b class="text-foreground tabular-nums">{{ rollup.openTickets }}</b> {{ t('groups.overview.nodeOpenTickets') }}</span>
            <span class="inline-flex items-center gap-1" :class="rollup.overdueTickets ? 'text-rose-600 dark:text-rose-400' : 'text-muted-foreground'"><Clock class="size-3.5" /><b class="tabular-nums">{{ rollup.overdueTickets }}</b> {{ t('groups.overview.nodeSlaOverdue') }}</span>
            <span class="inline-flex items-center gap-1" :class="rollup.criticalTickets || rollup.lineStops ? 'text-rose-600 dark:text-rose-400' : 'text-muted-foreground'"><AlertTriangle class="size-3.5" /><b class="tabular-nums">{{ rollup.criticalTickets }}</b> {{ t('groups.overview.nodeCritical', { count: rollup.lineStops }) }}</span>
          </div>
          <GroupHealthBar v-if="rollup && rollup.machineIds.length" :health="rollup.health" />
          <div class="flex flex-wrap items-center gap-1">
            <UsersRound class="size-3.5 text-muted-foreground" />
            <span v-if="!teams.length && !people.length" class="text-2xs italic text-muted-foreground">{{ t('groups.overview.noDedicatedTeam') }}</span>
            <NuxtLink v-for="c in teams" :key="`g-${c.targetId}`" :to="`/dashboard/personnel-groups/${c.targetId}`">
              <Badge :variant="c.isDirect ? 'default' : 'outline'" class="text-2xs" :title="c.isDirect ? (c.recipeName || t('groups.words.direct')) : t('groups.words.inheritedFrom', { group: c.sourceMachineGroupName })">
                {{ c.targetName }}<span v-if="!c.isDirect" class="opacity-70">&nbsp;↳</span>
              </Badge>
            </NuxtLink>
            <Badge v-for="c in people" :key="`p-${c.targetId}`" variant="secondary" class="text-2xs" :title="c.isDirect ? (c.source === 'group_lead' ? t('groups.words.groupLead') : c.recipeName || t('groups.words.direct')) : t('groups.words.inheritedFrom', { group: c.sourceMachineGroupName })">
              {{ c.targetName }}<span v-if="!c.isDirect" class="opacity-70">&nbsp;↳</span>
            </Badge>
          </div>
        </div>
      </div>
    </div>
    <ul v-if="isOpen && children.length" class="space-y-2 pl-4 sm:pl-6 border-l border-border ml-3">
      <MachineGroupOverviewNode
        v-for="child in children"
        :key="child.id"
        :group="child"
        :depth="depth + 1"
        :children-of="childrenOf"
        :rollups="rollups"
        :cells-of="cellsOf"
        :expanded="expanded"
        :visible="visible"
        @toggle="emit('toggle', $event)"
        @manage="emit('manage', $event)"
      />
    </ul>
  </li>
</template>
