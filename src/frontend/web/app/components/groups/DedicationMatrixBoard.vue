<script setup lang="ts">
import { computed, ref } from 'vue'
import { ChevronRight, ChevronDown, Plus, CornerDownRight, Crown } from 'lucide-vue-next'
import type { DedicationCell, DedicationMatrix, DedicationTargetType, TechnicianCoverage } from '~/types/groups'
import { cellKey, cellSourceLabel, disciplineName, indexCells, initials, matrixRows, technicianCoverage } from '~/utils/dedicationMatrix'
import { listItemContext } from '~/utils/contextMenuActions'
import type { ContextMenuCommand } from '~/types/contextMenu'

/**
 * The dedications board: machine groups (tree rows) x personnel groups or technicians (columns). A cell
 * is direct (set on that machine group), inherited (from the nearest dedicated ancestor) or empty;
 * people additionally show coverage through their teams. Clicking an empty or inherited cell dedicates
 * directly, clicking a direct one asks to remove it (both only with `canManage`).
 */
const props = defineProps<{
  matrix: DedicationMatrix
  mode: 'groups' | 'technicians'
  canManage: boolean
  rowFilter?: string
  columnFilter?: string
  disciplineFilter?: string
  uncoveredOnly?: boolean
  highlightTeamId?: string | null
}>()

const emit = defineEmits<{
  (e: 'dedicate', machineGroupId: string, targetType: DedicationTargetType, targetId: string, targetName: string): void
  (e: 'remove', machineGroupId: string, targetType: DedicationTargetType, targetId: string, targetName: string): void
}>()

const collapsed = ref(new Set<string>())
function toggle(id: string) {
  const next = new Set(collapsed.value)
  if (next.has(id)) next.delete(id)
  else next.add(id)
  collapsed.value = next
}

const index = computed(() => indexCells(props.matrix.cells))

interface Column { id: string; name: string; sub: string; type: DedicationTargetType }
const columns = computed<Column[]>(() => {
  const q = (props.columnFilter || '').trim().toLowerCase()
  if (props.mode === 'groups') {
    return props.matrix.personnelGroups
      .filter(g => !props.disciplineFilter || props.disciplineFilter === 'all' || String(g.discipline) === props.disciplineFilter)
      .filter(g => !q || g.name.toLowerCase().includes(q))
      .map(g => ({ id: g.id, name: g.name, sub: [disciplineName(g.discipline), g.shiftPattern].filter(Boolean).join(' · '), type: 'group' as const }))
  }
  const teamNames = new Map(props.matrix.personnelGroups.map(g => [g.id, g.name]))
  return props.matrix.technicians
    .filter(t => !q || t.userName.toLowerCase().includes(q))
    .map(t => ({ id: t.userId, name: t.userName, sub: t.personnelGroupIds.map(id => teamNames.get(id)).filter(Boolean).join(', ') || 'No team', type: 'person' as const }))
})

const allRows = computed(() => matrixRows(props.matrix.machineGroups))
const parentOf = computed(() => new Map(props.matrix.machineGroups.map(g => [g.id, g.parentId ?? null])))

function hiddenByCollapse(id: string): boolean {
  let parent = parentOf.value.get(id)
  const seen = new Set<string>()
  while (parent && !seen.has(parent)) {
    if (collapsed.value.has(parent)) return true
    seen.add(parent)
    parent = parentOf.value.get(parent) ?? null
  }
  return false
}

function coverageFor(machineGroupId: string, column: Column): TechnicianCoverage[] {
  if (column.type === 'group') {
    const cell = index.value.get(cellKey(machineGroupId, 'group', column.id))
    return cell ? [{ cell }] : []
  }
  return technicianCoverage(props.matrix, machineGroupId, column.id, index.value)
}

const rows = computed(() => {
  const q = (props.rowFilter || '').trim().toLowerCase()
  const filtering = !!q || !!props.uncoveredOnly
  return allRows.value.filter(r => {
    if (!filtering && hiddenByCollapse(r.group.id)) return false
    if (q && !r.group.name.toLowerCase().includes(q) && !r.group.groupType.toLowerCase().includes(q)) return false
    if (props.uncoveredOnly && columns.value.some(c => coverageFor(r.group.id, c).length > 0)) return false
    return true
  })
})

/** The coverage a cell shows: the technician's / team's own cell first, team coverage otherwise. */
function primary(list: TechnicianCoverage[]): TechnicianCoverage | null {
  return list[0] ?? null
}

function cellTitle(groupName: string, column: Column, list: TechnicianCoverage[]): string {
  if (!list.length) return `${column.name} is not dedicated to ${groupName}`
  return list.map(c => (c.viaGroup ? `Through team ${c.viaGroup.name}: ` : '') + cellSourceLabel(c.cell)).join('\n')
}

function ownDirect(list: TechnicianCoverage[]): DedicationCell | null {
  const own = list.find(c => !c.viaGroup)
  return own && own.cell.isDirect ? own.cell : null
}

function onCellClick(groupId: string, column: Column, list: TechnicianCoverage[]) {
  if (!props.canManage) return
  const direct = ownDirect(list)
  if (direct) {
    if (direct.source === 'group_lead') return // changed on the machine group itself
    emit('remove', groupId, column.type, column.id, column.name)
  } else {
    emit('dedicate', groupId, column.type, column.id, column.name)
  }
}

function cellContext(group: { id: string; name: string }, column: Column, list: TechnicianCoverage[]) {
  const direct = ownDirect(list)
  const commands: ContextMenuCommand[] = [
    { id: 'dedicate', label: `Dedicate ${column.name}`, icon: 'add', disabled: !props.canManage || !!direct, run: () => emit('dedicate', group.id, column.type, column.id, column.name) },
    { id: 'remove', label: 'Remove Dedication', icon: 'delete', danger: true, disabled: !props.canManage || !direct || direct.source === 'group_lead', run: () => emit('remove', group.id, column.type, column.id, column.name) }
  ]
  return { ...listItemContext('Dedication', { id: group.id, name: `${group.name} · ${column.name}` }, commands), link: `/dashboard/machine-groups/${group.id}` }
}

interface CellView {
  list: TechnicianCoverage[]
  state: 'direct' | 'team' | 'inherited' | 'empty'
  label: string
  title: string
  lead: boolean
}

/** One view model per visible cell, computed once per change instead of per template binding. */
const grid = computed(() => {
  const map = new Map<string, CellView>()
  for (const r of rows.value) {
    for (const c of columns.value) {
      const list = coverageFor(r.group.id, c)
      const first = primary(list)
      const state: CellView['state'] = !first ? 'empty' : first.viaGroup ? 'team' : first.cell.isDirect ? 'direct' : 'inherited'
      map.set(`${r.group.id}|${c.id}`, {
        list,
        state,
        label: first?.viaGroup ? first.viaGroup.name : state === 'direct' ? 'Direct' : state === 'inherited' ? 'Inherited' : '',
        title: cellTitle(r.group.name, c, list),
        lead: first?.cell.source === 'group_lead'
      })
    }
  }
  return map
})
const view = (groupId: string, columnId: string): CellView =>
  grid.value.get(`${groupId}|${columnId}`) ?? { list: [], state: 'empty', label: '', title: '', lead: false }

const STATE_CLASS: Record<CellView['state'], string> = {
  direct: 'bg-violet-600 text-white hover:bg-violet-700',
  team: 'bg-violet-500/15 text-violet-700 dark:text-violet-300 hover:bg-violet-500/25',
  inherited: 'border border-dashed border-violet-500/50 text-violet-700 dark:text-violet-300 hover:bg-violet-500/10',
  empty: 'text-muted-foreground/40 hover:bg-muted hover:text-foreground'
}

const GROUP_TYPE_TONE: Record<string, string> = {
  BusinessUnit: 'text-indigo-600 dark:text-indigo-400',
  Project: 'text-sky-600 dark:text-sky-400',
  Line: 'text-emerald-600 dark:text-emerald-400',
  SubLine: 'text-teal-600 dark:text-teal-400',
  Technological: 'text-amber-600 dark:text-amber-400'
}
</script>

<template>
  <div class="rounded-xl border border-border bg-card overflow-auto max-h-[70vh]" data-testid="dedication-board">
    <table class="min-w-full text-sm border-separate border-spacing-0">
      <thead class="sticky top-0 z-20 bg-card">
        <tr>
          <th scope="col" class="sticky left-0 z-30 bg-card text-left text-xs font-semibold text-muted-foreground px-3 py-2 border-b border-r border-border min-w-[16rem]">
            Machine group
          </th>
          <th
            v-for="c in columns"
            :key="c.id"
            scope="col"
            :class="c.id === highlightTeamId ? 'bg-primary/10' : ''"
            class="px-2 py-2 border-b border-border text-left align-bottom min-w-[7.5rem] max-w-[10rem]"
          >
            <NuxtLink v-if="c.type === 'group'" :to="`/dashboard/personnel-groups/${c.id}`" class="block text-xs font-semibold text-foreground hover:underline truncate" :title="c.name">{{ c.name }}</NuxtLink>
            <NuxtLink v-else :to="`/dashboard/users/${encodeURIComponent(c.id)}`" class="flex items-center gap-1.5 text-xs font-semibold text-foreground hover:underline" :title="c.name">
              <span class="inline-flex size-5 shrink-0 items-center justify-center rounded-full bg-muted text-[9px] font-bold">{{ initials(c.name) }}</span>
              <span class="truncate">{{ c.name }}</span>
            </NuxtLink>
            <div class="text-[10px] font-normal text-muted-foreground truncate" :title="c.sub">{{ c.sub }}</div>
          </th>
        </tr>
      </thead>
      <tbody>
        <tr v-if="rows.length === 0">
          <td :colspan="columns.length + 1" class="p-8 text-center text-sm text-muted-foreground">No machine group matches the filters.</td>
        </tr>
        <tr v-for="r in rows" :key="r.group.id" class="group/row" data-testid="board-row">
          <th scope="row" class="sticky left-0 z-10 bg-card group-hover/row:bg-muted/40 text-left font-normal px-3 py-1.5 border-b border-r border-border">
            <div class="flex items-center gap-1" :style="{ paddingLeft: `${r.depth * 0.9}rem` }">
              <button
                v-if="r.hasChildren"
                type="button"
                class="size-5 inline-flex items-center justify-center rounded hover:bg-muted"
                :aria-label="collapsed.has(r.group.id) ? `Expand ${r.group.name}` : `Collapse ${r.group.name}`"
                :aria-expanded="!collapsed.has(r.group.id)"
                @click="toggle(r.group.id)"
              >
                <ChevronRight v-if="collapsed.has(r.group.id)" class="size-3.5" />
                <ChevronDown v-else class="size-3.5" />
              </button>
              <span v-else class="size-5" />
              <NuxtLink :to="`/dashboard/machine-groups/${r.group.id}`" class="truncate hover:underline text-sm">{{ r.group.name }}</NuxtLink>
              <span class="text-[10px] ml-1 shrink-0" :class="GROUP_TYPE_TONE[r.group.groupType] ?? 'text-muted-foreground'">{{ r.group.groupType }}</span>
              <Crown v-if="r.group.leadEngineerName" class="size-3 text-amber-500 shrink-0" :title="`Lead: ${r.group.leadEngineerName}`" />
            </div>
          </th>
          <td
            v-for="c in columns"
            :key="c.id"
            :class="c.id === highlightTeamId ? 'bg-primary/5' : ''"
            class="border-b border-border p-1 text-center group-hover/row:bg-muted/30"
          >
            <button
              v-ctx="cellContext(r.group, c, view(r.group.id, c.id).list)"
              type="button"
              :title="view(r.group.id, c.id).title"
              :aria-label="view(r.group.id, c.id).title"
              :disabled="!canManage && view(r.group.id, c.id).state === 'empty'"
              :data-state="view(r.group.id, c.id).state"
              class="group/cell w-full h-8 rounded-md inline-flex items-center justify-center gap-1 text-[10px] font-semibold transition-colors"
              :class="[STATE_CLASS[view(r.group.id, c.id).state], canManage ? '' : 'cursor-default']"
              @click="onCellClick(r.group.id, c, view(r.group.id, c.id).list)"
            >
              <template v-if="view(r.group.id, c.id).state !== 'empty'">
                <Crown v-if="view(r.group.id, c.id).lead" class="size-3" />
                <CornerDownRight v-else-if="view(r.group.id, c.id).state === 'inherited'" class="size-3" />
                <span class="truncate max-w-[6rem]">{{ view(r.group.id, c.id).label }}</span>
              </template>
              <Plus v-else-if="canManage" class="size-3.5 opacity-0 group-hover/cell:opacity-100 group-focus-visible/cell:opacity-100" />
              <span v-else>·</span>
            </button>
          </td>
        </tr>
      </tbody>
    </table>
  </div>
</template>
