<script setup lang="ts">
import { enumLabel } from '~/utils/enumLabels'
import { useAppI18n } from '~/composables/useAppI18n'
import { computed } from 'vue'
import { Plus, Edit3, Trash2 } from 'lucide-vue-next'
import { Badge } from '~/components/ui/badge'
import type { MachineGroup } from '~/types/maintenance'
import { listItemContext } from '~/utils/contextMenuActions'

/**
 * One machine group and, recursively, its sub-groups - any depth (business unit > project > line >
 * sub-line > cell ...). The old manager rendered three fixed levels, so sub-lines were invisible.
 */
defineOptions({ name: 'MachineGroupTreeNode' })

const props = defineProps<{
  group: MachineGroup
  childrenByParent: Map<string, MachineGroup[]>
  depth: number
  selectedId?: string | null
  /** Ancestors of this node: a parent cycle in the data cannot recurse forever. */
  ancestors?: ReadonlySet<string>
}>()

const emit = defineEmits<{
  (e: 'add', parentId: string): void
  (e: 'edit', group: MachineGroup): void
  (e: 'delete', group: MachineGroup): void
}>()

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

/** Right-click menu of the row: the same actions as its buttons. */
const contextData = computed(() => listItemContext(t('groups.words.machineGroup'), { id: props.group.id, name: props.group.name }, [
  { id: 'add-sub-group', label: t('groups.tree.addSubGroup'), icon: 'add', run: () => emit('add', props.group.id) },
  { id: 'edit', label: t('groups.tree.editGroup'), icon: 'edit', run: () => emit('edit', props.group) },
  { id: 'delete', label: t('groups.tree.deleteGroup'), icon: 'delete', danger: true, run: () => emit('delete', props.group) }
]))

const lineage = computed(() => new Set([...(props.ancestors ?? []), props.group.id]))
const children = computed(() =>
  (props.childrenByParent.get(props.group.id) ?? []).filter(child => !lineage.value.has(child.id))
)

/** Colour of the level marker; cycles through the palette for deep trees. */
const LEVEL_DOT = ['bg-blue-500', 'bg-primary', 'bg-primary', 'bg-teal-500', 'bg-amber-500']
const dotClass = computed(() => LEVEL_DOT[props.depth % LEVEL_DOT.length])
</script>

<template>
  <li
    class="space-y-1.5"
    :class="depth > 0 ? 'ml-2 sm:ml-3 pl-2 sm:pl-3 border-l-2 border-border' : ''"
    role="treeitem"
    :aria-expanded="children.length > 0 ? true : undefined"
    :aria-selected="selectedId === group.id"
    :aria-level="depth + 1"
  >
    <div
      class="flex items-center justify-between gap-2 rounded-lg px-1.5 py-1"
      :class="selectedId === group.id ? 'bg-primary/10' : 'hover:bg-muted/50'"
      :data-group-id="group.id"
      v-ctx="contextData"
    >
      <div class="flex items-center gap-2 min-w-0">
        <span class="w-2.5 h-2.5 rounded-full shrink-0" :class="dotClass" aria-hidden="true"></span>
        <span class="text-xs text-foreground truncate" :class="depth === 0 ? 'font-bold text-sm' : 'font-semibold'">{{ group.name }}</span>
        <Badge v-if="group.groupType" variant="outline" class="text-xs font-bold py-0 px-1.5 shrink-0">
          {{ tEnum('groups.type', group.groupType) }}
        </Badge>
        <Badge v-if="group.machineIds?.length" variant="outline" class="text-xs py-0 px-1.5 shrink-0" data-testid="group-machine-count">
          {{ t('groups.tree.machines', { count: group.machineIds.length }) }}
        </Badge>
        <Badge v-if="group.leadEngineerName" variant="outline" class="text-xs border-primary/30 text-primary py-0 px-1.5 bg-primary/10 shrink-0 hidden sm:inline-flex">
          {{ t('groups.tree.lead', { name: group.leadEngineerName }) }}
        </Badge>
      </div>
      <div class="flex items-center gap-0.5 shrink-0">
        <button
          type="button"
          class="p-1 rounded text-muted-foreground hover:text-primary hover:bg-muted transition cursor-pointer"
          :aria-label="t('groups.tree.addSubGroupTo', { name: group.name })"
          :title="t('groups.tree.addSubGroupTitle')"
          @click="emit('add', group.id)"
        >
          <Plus class="h-3.5 w-3.5" />
        </button>
        <button
          type="button"
          class="p-1 rounded text-muted-foreground hover:text-foreground hover:bg-muted transition cursor-pointer"
          :aria-label="t('groups.tree.editName', { name: group.name })"
          :title="t('groups.tree.editTitle')"
          @click="emit('edit', group)"
        >
          <Edit3 class="h-3.5 w-3.5" />
        </button>
        <button
          type="button"
          class="p-1 rounded text-muted-foreground hover:text-destructive hover:bg-destructive/10 transition cursor-pointer"
          :aria-label="t('groups.tree.deleteName', { name: group.name })"
          :title="t('groups.tree.deleteTitle')"
          @click="emit('delete', group)"
        >
          <Trash2 class="h-3.5 w-3.5" />
        </button>
      </div>
    </div>

    <p v-if="group.description && depth === 0" class="text-xs text-muted-foreground pl-5">{{ group.description }}</p>

    <div v-if="group.machineTypes?.length" class="flex flex-wrap gap-1 pl-5">
      <span
        v-for="mt in group.machineTypes"
        :key="mt"
        class="text-2xs px-1.5 py-0.5 rounded-md bg-muted text-muted-foreground border border-border"
        data-testid="group-machine-type"
      >{{ enumLabel(mt) }}</span>
    </div>

    <ul v-if="children.length > 0" role="group" class="space-y-1.5">
      <MachineGroupTreeNode
        v-for="child in children"
        :key="child.id"
        :group="child"
        :children-by-parent="childrenByParent"
        :depth="depth + 1"
        :selected-id="selectedId"
        :ancestors="lineage"
        @add="emit('add', $event)"
        @edit="emit('edit', $event)"
        @delete="emit('delete', $event)"
      />
    </ul>
  </li>
</template>
